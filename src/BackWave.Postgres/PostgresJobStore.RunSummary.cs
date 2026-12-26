using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IAgentRunSummaryStore
{
    private const string SummaryColumns =
        """
        s.run_id, s.segment_id, s.agent, s.version, s.principal, s.subject, s.parent_run_id, s.status, s.wait_reason,
        s.waiting_since, s.attention, s.failure_reason, s.node_executions, s.started_at, s.ended_at, s.refreshed_at,
        s.budget_hold_effect, s.budget_hold_scope_key, s.budget_hold_scope_value, s.budget_hold_unit, s.budget_hold_bound,
        s.budget_hold_since
        """;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
        IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        RunSummaryArguments.RequireValidWrites(writes, _options.Bounds);
        if (writes.Count == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            WITH w AS (
                SELECT * FROM unnest(
                    @runIds, @segments, @agents, @agentVersions, @principals, @subjects, @parentRunIds, @statuses, @waitReasons,
                    @waitingSinces, @attentions, @failureReasons, @nodeExecutions, @startedAts, @endedAts, @versions, @staleFroms,
                    @walkFroms, @holdEffects, @holdScopeKeys, @holdScopeValues, @holdUnits, @holdBounds, @holdSinces)
                AS w(run_id, segment_id, agent, agent_version, principal, subject, parent_run_id, status, wait_reason,
                     waiting_since, attention, failure_reason, node_executions, started_at, ended_at, version, stale_from,
                     walk_from, hold_effect, hold_scope_key, hold_scope_value, hold_unit, hold_bound, hold_since)),
            {LockedInRunIdOrder("@runIds")}
            UPDATE backwave.agent_runs s SET
                segment_id = w.segment_id, agent = w.agent, version = w.agent_version, principal = w.principal, subject = w.subject,
                parent_run_id = w.parent_run_id, status = w.status, wait_reason = w.wait_reason, waiting_since = w.waiting_since,
                attention = w.attention, failure_reason = w.failure_reason, node_executions = w.node_executions,
                started_at = w.started_at, ended_at = w.ended_at, clean_version = w.version, refreshed_at = @now,
                stale_from = w.stale_from, walk_from = w.walk_from, budget_hold_effect = w.hold_effect,
                budget_hold_scope_key = w.hold_scope_key, budget_hold_scope_value = w.hold_scope_value, budget_hold_unit = w.hold_unit,
                budget_hold_bound = w.hold_bound, budget_hold_since = w.hold_since
            FROM w JOIN locked l ON l.run_id = w.run_id
            WHERE s.run_id = w.run_id AND (s.dirty_version = w.version OR s.clean_version < w.version) AND w.version <= s.dirty_version
            RETURNING s.run_id
            """,
            connection);
        var summaries = writes.Select(write => write.Summary).ToArray();
        command.Parameters.AddWithValue("runIds", summaries.Select(summary => summary.RunId).ToArray());
        command.Parameters.AddWithValue("segments", summaries.Select(summary => summary.Segment).ToArray());
        command.Parameters.AddWithValue("agents", summaries.Select(summary => summary.Agent).ToArray());
        command.Parameters.AddWithValue("agentVersions", summaries.Select(summary => summary.Version).ToArray());
        command.Parameters.AddWithValue("principals", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, summaries.Select(summary => summary.Principal).ToArray());
        command.Parameters.AddWithValue("subjects", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, summaries.Select(summary => summary.Subject).ToArray());
        command.Parameters.AddWithValue("parentRunIds", summaries.Select(summary => summary.ParentRunId).ToArray());
        command.Parameters.AddWithValue("statuses", summaries.Select(summary => summary.Status).ToArray());
        command.Parameters.AddWithValue("waitReasons", summaries.Select(summary => summary.WaitReason).ToArray());
        command.Parameters.AddWithValue("waitingSinces", summaries.Select(summary => summary.WaitingSince?.UtcTicks).ToArray());
        command.Parameters.AddWithValue("attentions", summaries.Select(summary => (short)(summary.Attention ? 1 : 0)).ToArray());
        command.Parameters.AddWithValue(
            "failureReasons", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, summaries.Select(summary => summary.FailureReason).ToArray());
        command.Parameters.AddWithValue("nodeExecutions", summaries.Select(summary => summary.NodeExecutions).ToArray());
        command.Parameters.AddWithValue("startedAts", summaries.Select(summary => summary.StartedAt.UtcTicks).ToArray());
        command.Parameters.AddWithValue("endedAts", summaries.Select(summary => summary.EndedAt?.UtcTicks).ToArray());
        command.Parameters.AddWithValue("versions", writes.Select(write => write.Version).ToArray());
        command.Parameters.AddWithValue("staleFroms", writes.Select(write => RunSummaryArguments.StaleFrom(write.DueAt, now)?.UtcTicks).ToArray());
        command.Parameters.AddWithValue("walkFroms", writes.Select(write => write.WalkFrom).ToArray());
        var holds = summaries.Select(summary => summary.BudgetHold).ToArray();
        command.Parameters.AddWithValue("holdEffects", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, holds.Select(hold => hold?.Effect).ToArray());
        command.Parameters.AddWithValue("holdScopeKeys", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, holds.Select(hold => hold?.ScopeKey).ToArray());
        command.Parameters.AddWithValue("holdScopeValues", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, holds.Select(hold => hold?.ScopeValue).ToArray());
        command.Parameters.AddWithValue("holdUnits", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text, holds.Select(hold => hold?.Unit).ToArray());
        command.Parameters.AddWithValue("holdBounds", holds.Select(hold => hold?.Bound).ToArray());
        command.Parameters.AddWithValue("holdSinces", holds.Select(hold => hold?.Since.UtcTicks).ToArray());
        command.Parameters.AddWithValue("now", now.UtcTicks);
        var accepted = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            accepted.Add(reader.GetGuid(0));
        }
        return [.. summaries.Select(summary => accepted.Contains(summary.RunId))];
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.ReadIds(runIds, _options.Bounds);
        if (ids.Length == 0)
        {
            return [];
        }
        var byKey = ids.ToDictionary(id => id.ToString("D"));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            WITH segments AS (
                SELECT a.value AS run_key, a.workflow_id FROM backwave.agent_run_attributes a
                WHERE a.key = '{RunAttribute.RunKey}' AND a.value = ANY(@runs)),
            gated AS (
                SELECT DISTINCT e.workflow_id, e.child_id FROM backwave.workflow_edges e
                JOIN segments s ON s.workflow_id = e.workflow_id)
            SELECT {MemberColumns}, g.child_id IS NOT NULL, CASE WHEN j.state = {(int)JobState.Succeeded} THEN j.output END, s.run_key
            FROM segments s
            JOIN backwave.jobs j ON j.workflow_id = s.workflow_id
            LEFT JOIN gated g ON g.workflow_id = j.workflow_id AND g.child_id = j.job_id
            ORDER BY j.workflow_id, j.sequence
            """,
            connection);
        command.Parameters.AddWithValue("runs", byKey.Keys.ToArray());
        var members = new List<RunMember>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            members.Add(new RunMember(
                byKey[reader.GetString(MemberColumnCount + 2)], ReadJob(reader), reader.GetBoolean(MemberColumnCount),
                reader.IsDBNull(MemberColumnCount + 1) ? (ReadOnlyMemory<byte>?)null : reader.GetFieldValue<byte[]>(MemberColumnCount + 1)));
        }
        return members;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.MemberIds(jobIds, _options.Bounds);
        if (ids.Length == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {MemberColumns}, CASE WHEN j.state = {(int)JobState.Succeeded} THEN j.output END
            FROM backwave.jobs j
            WHERE j.job_id = ANY(@ids) AND j.workflow_id IS NOT NULL
            """,
            connection);
        command.Parameters.AddWithValue("ids", ids);
        var members = new List<MemberRead>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            members.Add(new MemberRead(
                ReadJob(reader), reader.IsDBNull(MemberColumnCount) ? (ReadOnlyMemory<byte>?)null : reader.GetFieldValue<byte[]>(MemberColumnCount)));
        }
        return members;
    }

    private static readonly string MemberColumns = string.Join(", ", JobColumns.Split(',').Select(column => "j." + column.Trim()));

    private static readonly int MemberColumnCount = JobColumns.Split(',').Length;

    /// <inheritdoc/>
    public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => MarkAsync(runIds, "dirty_version = s.dirty_version + 1", "", cancellationToken);

    /// <inheritdoc/>
    public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => MarkAsync(
            runIds, $"stale_from = {DateTimeOffset.MinValue.UtcTicks}", " AND ended_at IS NULL AND dirty_version = clean_version", cancellationToken);

    private async ValueTask MarkAsync(IReadOnlyCollection<Guid> runIds, string set, string filter, CancellationToken cancellationToken)
    {
        var ids = RunSummaryArguments.MarkIds(runIds, _options.Bounds);
        if (ids.Length == 0)
        {
            return;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            WITH {LockedInRunIdOrder("@ids", filter)}
            UPDATE backwave.agent_runs s SET {set}
            FROM locked
            WHERE s.run_id = locked.run_id
            """,
            connection);
        command.Parameters.AddWithValue("ids", ids);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The rows are locked in run id order before the update, so two writes or marks that share rows wait for each
    // other instead of each holding a row the other waits for. An update alone locks them in the order its plan
    // meets them, which differs between plans.
    private static string LockedInRunIdOrder(string ids, string filter = "")
        => $"locked AS MATERIALIZED (SELECT run_id FROM backwave.agent_runs WHERE run_id = ANY({ids}){filter} ORDER BY run_id FOR UPDATE)";

    /// <inheritdoc/>
    public async ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            $"""
            DELETE FROM backwave.agent_runs r
            WHERE r.run_id = @runId
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.key = '{RunAttribute.RunKey}' AND a.value = r.run_id::text)
            """,
            connection);
        delete.Parameters.AddWithValue("runId", runId);
        if (await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
        {
            return true;
        }
        await using var touch = Cmd("UPDATE backwave.agent_runs SET refreshed_at = @now WHERE run_id = @runId", connection);
        touch.Parameters.AddWithValue("runId", runId);
        touch.Parameters.AddWithValue("now", now.UtcTicks);
        await touch.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var statement = ClaimStatement(query, RunSummaryArguments.PageSize(query.Limit, _options.Bounds), now);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(statement, connection);
        var rows = new List<DirtyRunSummary>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new DirtyRunSummary(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }
        return rows;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var statement = ListStatement(query, RunSummaryArguments.PageSize(query.Limit, _options.Bounds));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(statement, connection);
        var rows = new List<RunSummaryRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadSummaryRow(reader));
        }
        return rows;
    }

    /// <inheritdoc/>
    public async ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var statement = CountStatement(filter, limit);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(statement, connection);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var statement = GroupCountStatement(filter, limit);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(statement, connection);
        var groups = new List<RunSummaryGroupCount>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            groups.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetInt16(2) == 1, reader.GetInt64(3)));
        }
        return groups;
    }

    internal readonly record struct SummaryStatement(string Sql, NpgsqlParameter[] Parameters);

    internal static SummaryStatement ClaimStatement(DirtyRunSummaryQuery query, int limit, DateTimeOffset now)
    {
        List<NpgsqlParameter> parameters =
        [
            new("refreshedBefore", query.RefreshedBefore.UtcTicks), new("staleBefore", query.StaleBefore.UtcTicks), new("limit", limit),
            new("now", now.UtcTicks),
        ];
        var agents = "";
        if (query.Agents is not null)
        {
            agents = "AND s.agent = ANY(@agents)";
            parameters.Add(new("agents", query.Agents.ToArray()));
        }
        return new(
            $"""
            WITH dirty AS MATERIALIZED (
                SELECT s.run_id, s.refreshed_at FROM backwave.agent_runs s
                WHERE s.dirty_version > s.clean_version AND s.refreshed_at < @refreshedBefore {agents}
                ORDER BY s.refreshed_at, s.run_id
                LIMIT @limit
                FOR UPDATE SKIP LOCKED),
            stale AS MATERIALIZED (
                SELECT s.run_id, s.stale_from FROM backwave.agent_runs s
                WHERE s.ended_at IS NULL AND s.dirty_version = s.clean_version AND s.stale_from IS NOT NULL
                  AND s.stale_from < @staleBefore {agents}
                ORDER BY s.stale_from, s.run_id
                LIMIT @limit - (SELECT count(*) FROM dirty)
                FOR UPDATE SKIP LOCKED),
            taken AS (
                SELECT run_id, 0 AS stale, refreshed_at AS since FROM dirty
                UNION ALL
                SELECT run_id, 1 AS stale, stale_from AS since FROM stale),
            claimed AS (
                UPDATE backwave.agent_runs s
                SET refreshed_at = @now, stale_from = CASE WHEN taken.stale = 1 THEN @now ELSE s.stale_from END
                FROM taken
                WHERE s.run_id = taken.run_id
                RETURNING s.run_id, s.agent, s.dirty_version, s.walk_from, taken.stale, taken.since)
            SELECT run_id, agent, dirty_version, walk_from FROM claimed
            ORDER BY stale, since, run_id
            """,
            [.. parameters]);
    }

    internal static SummaryStatement ListStatement(RunSummaryQuery query, int limit)
    {
        List<NpgsqlParameter> parameters = [new("limit", limit)];
        var where = FilterConditions(query.Filter, parameters);
        if (query.After is { } after)
        {
            where.Add("(s.started_at, s.run_id) < (@afterStartedAt, @afterRunId)");
            parameters.Add(new("afterStartedAt", after.StartedAt.UtcTicks));
            parameters.Add(new("afterRunId", after.RunId));
        }
        return new(
            $"""
            SELECT {SummaryColumns} FROM backwave.agent_runs s
            {WhereClause(where)}
            ORDER BY s.started_at DESC, s.run_id DESC
            LIMIT @limit
            """,
            [.. parameters]);
    }

    /// <summary>The count of the rows the filter matches, which stops reading at the limit.</summary>
    internal static SummaryStatement CountStatement(RunSummaryFilter filter, long limit)
    {
        var matched = MatchedStatement(filter, limit, "1");
        return matched with { Sql = $"SELECT count(*) FROM ({matched.Sql}) AS matched" };
    }

    internal static SummaryStatement GroupCountStatement(RunSummaryFilter filter, long limit)
    {
        var matched = MatchedStatement(filter, limit, "s.status, s.wait_reason, s.attention");
        return matched with
        {
            Sql = $"SELECT status, wait_reason, attention, count(*) FROM ({matched.Sql}) AS matched GROUP BY status, wait_reason, attention",
        };
    }

    private static bool ReadsTheSummariesFirst(RunSummaryFilter filter) => filter.Attributes.Count == 0 || filter.ParentRunId is not null;

    // Not a semi-join: written as one, the planner reads the whole table into a hash join once the attribute is common.
    // The lateral probe keeps the read at the attribute rows it takes, up to the limit.
    private static SummaryStatement MatchedStatement(RunSummaryFilter filter, long limit, string columns)
    {
        List<NpgsqlParameter> parameters = [new("limit", limit)];
        if (ReadsTheSummariesFirst(filter))
        {
            var where = FilterConditions(filter, parameters);
            return new($"SELECT {columns} FROM backwave.agent_runs s {WhereClause(where)} LIMIT @limit", [.. parameters]);
        }
        var driver = filter.Attributes[0];
        var probe = FilterConditions(filter with { Attributes = [.. filter.Attributes.Skip(1)] }, parameters);
        probe.Insert(0, "s.segment_id = d.workflow_id");
        parameters.Add(new("driverKey", driver.Key));
        parameters.Add(new("driverValue", driver.Value));
        return new(
            $"""
            SELECT m.* FROM backwave.agent_run_attributes d
            CROSS JOIN LATERAL (SELECT {columns} FROM backwave.agent_runs s {WhereClause(probe)} LIMIT 1) AS m
            WHERE d.key = @driverKey AND d.value = @driverValue
            LIMIT @limit
            """,
            [.. parameters]);
    }

    private NpgsqlCommand Cmd(SummaryStatement statement, NpgsqlConnection connection)
    {
        var command = Cmd(statement.Sql, connection);
        command.Parameters.AddRange(statement.Parameters);
        return command;
    }

    private async ValueTask UpsertStartSummaryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RunSummaryValues summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            INSERT INTO backwave.agent_runs (
                run_id, segment_id, agent, version, principal, subject, parent_run_id, status, wait_reason, waiting_since,
                attention, failure_reason, node_executions, started_at, ended_at, dirty_version, clean_version, refreshed_at)
            VALUES (
                @runId, @segment, @agent, @agentVersion, @principal, @subject, @parentRunId, @status, @waitReason, @waitingSince,
                @attention, @failureReason, @nodeExecutions, @startedAt, @endedAt, 1, 0, @now)
            ON CONFLICT (run_id) DO UPDATE SET
                segment_id = EXCLUDED.segment_id, agent = EXCLUDED.agent, version = EXCLUDED.version,
                principal = EXCLUDED.principal, subject = EXCLUDED.subject, parent_run_id = EXCLUDED.parent_run_id,
                status = EXCLUDED.status, wait_reason = EXCLUDED.wait_reason, waiting_since = EXCLUDED.waiting_since,
                attention = EXCLUDED.attention, failure_reason = EXCLUDED.failure_reason,
                node_executions = EXCLUDED.node_executions, started_at = EXCLUDED.started_at, ended_at = EXCLUDED.ended_at,
                dirty_version = 1, clean_version = 0, refreshed_at = EXCLUDED.refreshed_at, walk_from = NULL,
                budget_hold_effect = NULL, budget_hold_scope_key = NULL, budget_hold_scope_value = NULL, budget_hold_unit = NULL,
                budget_hold_bound = NULL, budget_hold_since = NULL
            """,
            connection, transaction);
        AddSummaryParameters(command, summary);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddSummaryParameters(NpgsqlCommand command, RunSummaryValues summary)
    {
        command.Parameters.AddWithValue("runId", summary.RunId);
        command.Parameters.AddWithValue("segment", summary.Segment);
        command.Parameters.AddWithValue("agent", summary.Agent);
        command.Parameters.AddWithValue("agentVersion", summary.Version);
        command.Parameters.AddWithValue("principal", (object?)summary.Principal ?? DBNull.Value);
        command.Parameters.AddWithValue("subject", (object?)summary.Subject ?? DBNull.Value);
        command.Parameters.AddWithValue("parentRunId", (object?)summary.ParentRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("status", summary.Status);
        command.Parameters.AddWithValue("waitReason", (object?)summary.WaitReason ?? DBNull.Value);
        command.Parameters.AddWithValue("waitingSince", (object?)summary.WaitingSince?.UtcTicks ?? DBNull.Value);
        command.Parameters.AddWithValue("attention", (short)(summary.Attention ? 1 : 0));
        command.Parameters.AddWithValue("failureReason", (object?)summary.FailureReason ?? DBNull.Value);
        command.Parameters.AddWithValue("nodeExecutions", summary.NodeExecutions);
        command.Parameters.AddWithValue("startedAt", summary.StartedAt.UtcTicks);
        command.Parameters.AddWithValue("endedAt", (object?)summary.EndedAt?.UtcTicks ?? DBNull.Value);
    }

    // One condition per set filter value, so the planner sees only the columns the filter names and picks the index
    // that leads with them.
    private static List<string> FilterConditions(RunSummaryFilter filter, List<NpgsqlParameter> parameters)
    {
        var where = new List<string>();
        if (filter.Agent is { } agent)
        {
            where.Add("s.agent = @agent");
            parameters.Add(new("agent", agent));
        }
        if (filter.Status is { } status)
        {
            where.Add("s.status = @status");
            parameters.Add(new("status", status));
        }
        if (filter.WaitReason is { } waitReason)
        {
            where.Add("s.wait_reason = @waitReason");
            parameters.Add(new("waitReason", waitReason));
        }
        if (filter.Attention)
        {
            where.Add("s.attention = 1");
        }
        if (filter.ParentRunId is { } parentRunId)
        {
            where.Add("s.parent_run_id = @parentRunId");
            parameters.Add(new("parentRunId", parentRunId));
        }
        for (var i = 0; i < filter.Attributes.Count; i++)
        {
            var attribute = filter.Attributes[i];
            where.Add(
                $"EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.key = @key{i} AND a.value = @value{i} AND a.workflow_id = s.segment_id)");
            parameters.Add(new($"key{i}", attribute.Key));
            parameters.Add(new($"value{i}", attribute.Value));
        }
        return where;
    }

    private static string WhereClause(List<string> where) => where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);

    private static RunSummaryRow ReadSummaryRow(NpgsqlDataReader reader) => new(
        new RunSummaryValues
        {
            RunId = reader.GetGuid(0),
            Segment = reader.GetGuid(1),
            Agent = reader.GetString(2),
            Version = reader.GetInt32(3),
            Principal = reader.IsDBNull(4) ? null : reader.GetString(4),
            Subject = reader.IsDBNull(5) ? null : reader.GetString(5),
            ParentRunId = reader.IsDBNull(6) ? null : reader.GetGuid(6),
            Status = reader.GetInt32(7),
            WaitReason = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            WaitingSince = reader.IsDBNull(9) ? null : Instant(reader.GetInt64(9)),
            Attention = reader.GetInt16(10) == 1,
            FailureReason = reader.IsDBNull(11) ? null : reader.GetString(11),
            NodeExecutions = reader.GetInt32(12),
            StartedAt = Instant(reader.GetInt64(13)),
            EndedAt = reader.IsDBNull(14) ? null : Instant(reader.GetInt64(14)),
            BudgetHold = reader.IsDBNull(16)
                ? null
                : new()
                {
                    Effect = reader.GetString(16),
                    ScopeKey = reader.GetString(17),
                    ScopeValue = reader.GetString(18),
                    Unit = reader.GetString(19),
                    Bound = reader.IsDBNull(20) ? null : reader.GetInt64(20),
                    Since = Instant(reader.GetInt64(21)),
                },
        },
        Instant(reader.GetInt64(15)));
}
