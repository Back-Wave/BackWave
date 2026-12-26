using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IAgentRunSummaryStore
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
        return await InWriteTransactionAsync(
            transaction: null,
            async (connection, transaction, _) =>
            {
                var accepted = new bool[writes.Count];
                for (var i = 0; i < writes.Count; i++)
                {
                    var write = writes[i];
                    await using var command = Cmd(
                        """
                        UPDATE backwave_agent_runs SET
                            segment_id = $segment, agent = $agent, version = $agentVersion, principal = $principal, subject = $subject,
                            parent_run_id = $parentRunId, status = $status, wait_reason = $waitReason, waiting_since = $waitingSince,
                            attention = $attention, failure_reason = $failureReason, node_executions = $nodeExecutions,
                            started_at = $startedAt, ended_at = $endedAt, clean_version = $version, refreshed_at = $now,
                            stale_from = $staleFrom, walk_from = $walkFrom, budget_hold_effect = $holdEffect,
                            budget_hold_scope_key = $holdScopeKey, budget_hold_scope_value = $holdScopeValue, budget_hold_unit = $holdUnit,
                            budget_hold_bound = $holdBound, budget_hold_since = $holdSince
                        WHERE run_id = $runId AND (dirty_version = $version OR clean_version < $version) AND $version <= dirty_version
                        """,
                        connection, transaction);
                    AddSummaryParameters(command, write.Summary);
                    AddHoldParameters(command, write.Summary.BudgetHold);
                    command.Parameters.AddWithValue("$version", write.Version);
                    command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
                    command.Parameters.AddWithValue(
                        "$staleFrom", RunSummaryArguments.StaleFrom(write.DueAt, now) is { } staleFrom ? SqliteValueCodec.ToTicks(staleFrom) : DBNull.Value);
                    command.Parameters.AddWithValue("$walkFrom", IdOrNull(write.WalkFrom));
                    accepted[i] = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
                }
                return ((IReadOnlyList<bool>)accepted, accepted.Any(written => written));
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.ReadIds(runIds, _options.Bounds);
        if (ids.Length == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            WITH segments AS (
                SELECT a.value AS run_key, a.workflow_id FROM backwave_agent_run_attributes a
                WHERE a.key = '{RunAttribute.RunKey}' AND a.value IN (SELECT value FROM json_each($runs))),
            gated AS (
                SELECT DISTINCT e.workflow_id, e.child_id FROM backwave_workflow_edges e
                JOIN segments s ON s.workflow_id = e.workflow_id)
            SELECT {MemberColumns}, g.child_id IS NOT NULL, CASE WHEN j.state = {(int)JobState.Succeeded} THEN j.output END, s.run_key
            FROM segments s
            JOIN backwave_jobs j ON j.workflow_id = s.workflow_id
            LEFT JOIN gated g ON g.workflow_id = j.workflow_id AND g.child_id = j.job_id
            ORDER BY j.workflow_id, j.sequence
            """,
            connection);
        command.Parameters.AddWithValue("$runs", JsonIds(ids));
        return await ReadAllAsync(
            command,
            reader => new RunMember(
                SqliteValueCodec.ToGuid(reader.GetString(MemberColumnCount + 2)), ReadJob(reader), reader.GetInt64(MemberColumnCount) != 0,
                reader.IsDBNull(MemberColumnCount + 1) ? (ReadOnlyMemory<byte>?)null : (byte[])reader[MemberColumnCount + 1]),
            cancellationToken).ConfigureAwait(false);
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
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {MemberColumns}, CASE WHEN j.state = {(int)JobState.Succeeded} THEN j.output END
            FROM backwave_jobs j
            WHERE j.job_id IN (SELECT value FROM json_each($ids)) AND j.workflow_id IS NOT NULL
            """,
            connection);
        command.Parameters.AddWithValue("$ids", JsonIds(ids));
        return await ReadAllAsync(
            command,
            reader => new MemberRead(
                ReadJob(reader), reader.IsDBNull(MemberColumnCount) ? (ReadOnlyMemory<byte>?)null : (byte[])reader[MemberColumnCount]),
            cancellationToken).ConfigureAwait(false);
    }

    private static readonly string MemberColumns = string.Join(", ", JobColumns.Split(',').Select(column => "j." + column.Trim()));

    private static readonly int MemberColumnCount = JobColumns.Split(',').Length;

    /// <inheritdoc/>
    public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => MarkAsync(runIds, "dirty_version = dirty_version + 1", "", cancellationToken);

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
        await InWriteTransactionAsync(
            transaction: null,
            async (connection, transaction, _) =>
            {
                await using var command = Cmd(
                    $"UPDATE backwave_agent_runs SET {set} WHERE run_id IN (SELECT value FROM json_each($ids)){filter}", connection, transaction);
                command.Parameters.AddWithValue("$ids", JsonIds(ids));
                return (await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false), true);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => await InWriteTransactionAsync(
            transaction: null,
            async (connection, transaction, _) =>
            {
                await using var delete = Cmd(
                    $"""
                    DELETE FROM backwave_agent_runs
                    WHERE run_id = $runId
                      AND NOT EXISTS (SELECT 1 FROM backwave_agent_run_attributes a
                                      WHERE a.key = '{RunAttribute.RunKey}' AND a.value = backwave_agent_runs.run_id)
                    """,
                    connection, transaction);
                delete.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(runId));
                if (await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    return (true, true);
                }
                await using var touch = Cmd("UPDATE backwave_agent_runs SET refreshed_at = $now WHERE run_id = $runId", connection, transaction);
                touch.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(runId));
                touch.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
                await touch.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                return (false, true);
            },
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = RunSummaryArguments.PageSize(query.Limit, _options.Bounds);
        var agents = query.Agents is null ? "" : "AND s.agent IN (SELECT value FROM json_each($agents))";
        // RETURNING gives the values after the update and in no set order, so the claim reads its page in the group
        // order first and then stamps it. The write transaction holds SQLite's one write lock across both statements.
        return await InWriteTransactionAsync(
            transaction: null,
            async (connection, transaction, _) =>
            {
                await using var pick = Cmd(
                    $"""
                    SELECT run_id, agent, dirty_version, walk_from, stale FROM (
                        SELECT * FROM (
                            SELECT s.run_id, s.agent, s.dirty_version, s.walk_from, 0 AS stale, s.refreshed_at AS since FROM backwave_agent_runs s
                            WHERE s.dirty_version > s.clean_version AND s.refreshed_at < $refreshedBefore {agents}
                            ORDER BY s.refreshed_at, s.run_id
                            LIMIT $limit)
                        UNION ALL
                        SELECT * FROM (
                            SELECT s.run_id, s.agent, s.dirty_version, s.walk_from, 1 AS stale, s.stale_from AS since FROM backwave_agent_runs s
                            WHERE s.ended_at IS NULL AND s.dirty_version = s.clean_version AND s.stale_from IS NOT NULL
                              AND s.stale_from < $staleBefore {agents}
                            ORDER BY s.stale_from, s.run_id
                            LIMIT $limit))
                    ORDER BY stale, since, run_id
                    LIMIT $limit
                    """,
                    connection, transaction);
                if (query.Agents is not null)
                {
                    pick.Parameters.AddWithValue("$agents", JsonSerializer.Serialize([.. query.Agents], StoreJson.Default.StringArray));
                }
                pick.Parameters.AddWithValue("$refreshedBefore", SqliteValueCodec.ToTicks(query.RefreshedBefore));
                pick.Parameters.AddWithValue("$staleBefore", SqliteValueCodec.ToTicks(query.StaleBefore));
                pick.Parameters.AddWithValue("$limit", limit);
                var picked = await ReadAllAsync(
                    pick,
                    reader => (Row: new DirtyRunSummary(
                            SqliteValueCodec.ToGuid(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2),
                            reader.IsDBNull(3) ? null : SqliteValueCodec.ToGuid(reader.GetString(3))),
                        Stale: reader.GetInt32(4) == 1),
                    cancellationToken).ConfigureAwait(false);
                IReadOnlyList<DirtyRunSummary> claimed = [.. picked.Select(pick => pick.Row)];
                if (claimed.Count == 0)
                {
                    return (claimed, false);
                }
                await using var stamp = Cmd(
                    """
                    UPDATE backwave_agent_runs
                    SET refreshed_at = $now, stale_from = CASE WHEN run_id IN (SELECT value FROM json_each($stale)) THEN $now ELSE stale_from END
                    WHERE run_id IN (SELECT value FROM json_each($ids))
                    """,
                    connection, transaction);
                stamp.Parameters.AddWithValue("$ids", JsonIds(claimed.Select(row => row.RunId)));
                stamp.Parameters.AddWithValue("$stale", JsonIds(picked.Where(pick => pick.Stale).Select(pick => pick.Row.RunId)));
                stamp.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
                await stamp.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                return (claimed, true);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = RunSummaryArguments.PageSize(query.Limit, _options.Bounds);
        List<SqliteParameter> parameters = [new("$limit", limit)];
        var where = FilterConditions(query.Filter, parameters);
        if (query.After is { } after)
        {
            where.Add("(s.started_at, s.run_id) < ($afterStartedAt, $afterRunId)");
            parameters.Add(new("$afterStartedAt", SqliteValueCodec.ToTicks(after.StartedAt)));
            parameters.Add(new("$afterRunId", SqliteValueCodec.ToText(after.RunId)));
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {SummaryColumns} FROM backwave_agent_runs s
            {WhereClause(where)}
            ORDER BY s.started_at DESC, s.run_id DESC
            LIMIT $limit
            """,
            connection);
        command.Parameters.AddRange(parameters);
        return await ReadAllAsync(command, ReadSummaryRow, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var (sql, parameters) = CountStatement(filter, limit);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(sql, connection);
        command.Parameters.AddRange(parameters);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var (sql, parameters) = GroupCountStatement(filter, limit);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(sql, connection);
        command.Parameters.AddRange(parameters);
        var groups = new List<RunSummaryGroupCount>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            groups.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetInt64(2) == 1, reader.GetInt64(3)));
        }
        return groups;
    }

    internal static (string Sql, SqliteParameter[] Parameters) CountStatement(RunSummaryFilter filter, long limit)
    {
        List<SqliteParameter> parameters = [new("$limit", limit)];
        var where = FilterConditions(filter, parameters);
        return ($"SELECT count(*) FROM (SELECT 1 FROM backwave_agent_runs s {WhereClause(where)} LIMIT $limit)", [.. parameters]);
    }

    internal static (string Sql, SqliteParameter[] Parameters) GroupCountStatement(RunSummaryFilter filter, long limit)
    {
        List<SqliteParameter> parameters = [new("$limit", limit)];
        var where = FilterConditions(filter, parameters);
        return (
            $"""
             SELECT status, wait_reason, attention, count(*) FROM (
                 SELECT s.status, s.wait_reason, s.attention FROM backwave_agent_runs s {WhereClause(where)} LIMIT $limit)
             GROUP BY status, wait_reason, attention
             """,
            [.. parameters]);
    }

    private async ValueTask UpsertStartSummaryAsync(
        SqliteConnection connection, SqliteTransaction transaction, RunSummaryValues summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            INSERT OR REPLACE INTO backwave_agent_runs (
                run_id, segment_id, agent, version, principal, subject, parent_run_id, status, wait_reason, waiting_since,
                attention, failure_reason, node_executions, started_at, ended_at, dirty_version, clean_version, refreshed_at)
            VALUES (
                $runId, $segment, $agent, $agentVersion, $principal, $subject, $parentRunId, $status, $waitReason, $waitingSince,
                $attention, $failureReason, $nodeExecutions, $startedAt, $endedAt, 1, 0, $now)
            """,
            connection, transaction);
        AddSummaryParameters(command, summary);
        command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddSummaryParameters(SqliteCommand command, RunSummaryValues summary)
    {
        command.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(summary.RunId));
        command.Parameters.AddWithValue("$segment", SqliteValueCodec.ToText(summary.Segment));
        command.Parameters.AddWithValue("$agent", summary.Agent);
        command.Parameters.AddWithValue("$agentVersion", summary.Version);
        command.Parameters.AddWithValue("$principal", (object?)summary.Principal ?? DBNull.Value);
        command.Parameters.AddWithValue("$subject", (object?)summary.Subject ?? DBNull.Value);
        command.Parameters.AddWithValue("$parentRunId", IdOrNull(summary.ParentRunId));
        command.Parameters.AddWithValue("$status", summary.Status);
        command.Parameters.AddWithValue("$waitReason", (object?)summary.WaitReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$waitingSince", summary.WaitingSince is { } waitingSince ? SqliteValueCodec.ToTicks(waitingSince) : DBNull.Value);
        command.Parameters.AddWithValue("$attention", summary.Attention ? 1 : 0);
        command.Parameters.AddWithValue("$failureReason", (object?)summary.FailureReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$nodeExecutions", summary.NodeExecutions);
        command.Parameters.AddWithValue("$startedAt", SqliteValueCodec.ToTicks(summary.StartedAt));
        command.Parameters.AddWithValue("$endedAt", summary.EndedAt is { } endedAt ? SqliteValueCodec.ToTicks(endedAt) : DBNull.Value);
    }

    private static void AddHoldParameters(SqliteCommand command, RunSummaryBudgetHold? hold)
    {
        command.Parameters.AddWithValue("$holdEffect", (object?)hold?.Effect ?? DBNull.Value);
        command.Parameters.AddWithValue("$holdScopeKey", (object?)hold?.ScopeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$holdScopeValue", (object?)hold?.ScopeValue ?? DBNull.Value);
        command.Parameters.AddWithValue("$holdUnit", (object?)hold?.Unit ?? DBNull.Value);
        command.Parameters.AddWithValue("$holdBound", (object?)hold?.Bound ?? DBNull.Value);
        command.Parameters.AddWithValue("$holdSince", hold is { } held ? SqliteValueCodec.ToTicks(held.Since) : DBNull.Value);
    }

    // One condition per set filter value, so the planner sees only the columns the filter names and picks the index
    // that leads with them.
    private static List<string> FilterConditions(RunSummaryFilter filter, List<SqliteParameter> parameters)
    {
        var where = new List<string>();
        if (filter.Agent is { } agent)
        {
            where.Add("s.agent = $agent");
            parameters.Add(new("$agent", agent));
        }
        if (filter.Status is { } status)
        {
            where.Add("s.status = $status");
            parameters.Add(new("$status", status));
        }
        if (filter.WaitReason is { } waitReason)
        {
            where.Add("s.wait_reason = $waitReason");
            parameters.Add(new("$waitReason", waitReason));
        }
        if (filter.Attention)
        {
            where.Add("s.attention = 1");
        }
        if (filter.ParentRunId is { } parentRunId)
        {
            where.Add("s.parent_run_id = $parentRunId");
            parameters.Add(new("$parentRunId", SqliteValueCodec.ToText(parentRunId)));
        }
        for (var i = 0; i < filter.Attributes.Count; i++)
        {
            var attribute = filter.Attributes[i];
            where.Add(
                $"EXISTS (SELECT 1 FROM backwave_agent_run_attributes a WHERE a.key = $key{i} AND a.value = $value{i} AND a.workflow_id = s.segment_id)");
            parameters.Add(new($"$key{i}", attribute.Key));
            parameters.Add(new($"$value{i}", attribute.Value));
        }
        return where;
    }

    private static string WhereClause(List<string> where) => where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);

    private static RunSummaryRow ReadSummaryRow(SqliteDataReader reader) => new(
        new RunSummaryValues
        {
            RunId = SqliteValueCodec.ToGuid(reader.GetString(0)),
            Segment = SqliteValueCodec.ToGuid(reader.GetString(1)),
            Agent = reader.GetString(2),
            Version = reader.GetInt32(3),
            Principal = reader.IsDBNull(4) ? null : reader.GetString(4),
            Subject = reader.IsDBNull(5) ? null : reader.GetString(5),
            ParentRunId = reader.IsDBNull(6) ? null : SqliteValueCodec.ToGuid(reader.GetString(6)),
            Status = reader.GetInt32(7),
            WaitReason = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            WaitingSince = reader.IsDBNull(9) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(9)),
            Attention = reader.GetInt64(10) == 1,
            FailureReason = reader.IsDBNull(11) ? null : reader.GetString(11),
            NodeExecutions = reader.GetInt32(12),
            StartedAt = SqliteValueCodec.FromTicks(reader.GetInt64(13)),
            EndedAt = reader.IsDBNull(14) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(14)),
            BudgetHold = reader.IsDBNull(16)
                ? null
                : new()
                {
                    Effect = reader.GetString(16),
                    ScopeKey = reader.GetString(17),
                    ScopeValue = reader.GetString(18),
                    Unit = reader.GetString(19),
                    Bound = reader.IsDBNull(20) ? null : reader.GetInt64(20),
                    Since = SqliteValueCodec.FromTicks(reader.GetInt64(21)),
                },
        },
        SqliteValueCodec.FromTicks(reader.GetInt64(15)));
}
