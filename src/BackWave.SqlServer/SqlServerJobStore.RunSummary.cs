using System.Data;
using System.Data.SqlTypes;
using System.Text.Json;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IAgentRunSummaryStore
{
    private const string RunSummaryColumns =
        "s.run_id, s.segment_id, s.agent, s.version, s.principal, s.subject, s.parent_run_id, s.status, s.wait_reason, " +
        "s.waiting_since, s.attention, s.failure_reason, s.node_executions, s.started_at, s.ended_at, s.refreshed_at";

    // Under READ_COMMITTED_SNAPSHOT a DELETE reads its own table with locks but every other table as it was when the
    // statement began, so a delete that waited for the row of a run that was starting would miss the run's new index
    // rows and delete its row. READCOMMITTEDLOCK reads the index rows as they are once the delete holds the row, and
    // FORCESEEK keeps that locking read to the run's own index rows, so it waits for no other run's open write.
    private const string RunIndexRowsNow = "WITH (READCOMMITTEDLOCK, FORCESEEK)";

    /// <inheritdoc/>
    public async ValueTask<bool> WriteRunSummaryAsync(
        RunSummaryValues summary, long version, DateTimeOffset? dueAt, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        summary.Validate(options.Bounds);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            UPDATE backwave.agent_runs
            SET segment_id = @segment, agent = @agent, version = @definitionVersion, principal = @principal, subject = @subject,
                parent_run_id = @parent, status = @status, wait_reason = @waitReason, waiting_since = @waitingSince,
                attention = @attention, failure_reason = @failureReason, node_executions = @nodeExecutions,
                started_at = @startedAt, ended_at = @endedAt, clean_version = @readVersion, refreshed_at = @now,
                stale_from = @staleFrom
            WHERE run_id = @runId AND (dirty_version = @readVersion OR clean_version < @readVersion) AND @readVersion <= dirty_version
            """,
            connection);
        AddRunSummaryValues(command, summary);
        command.Parameters.Add("readVersion", SqlDbType.BigInt).Value = version;
        command.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
        command.Parameters.Add("staleFrom", SqlDbType.BigInt).Value = (object?)RunSummaryArguments.StaleFrom(dueAt, now)?.UtcTicks ?? DBNull.Value;
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.ReadIds(runIds, options.Bounds);
        if (ids.Length == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
             WITH bw_segments AS (
                 SELECT a.run_id, a.workflow_id FROM backwave.agent_run_attributes a
                 WHERE a.run_id IN (SELECT r.run_id FROM OPENJSON(@runs) WITH (run_id uniqueidentifier '$') r)),
             bw_gated AS (
                 SELECT DISTINCT e.workflow_id, e.child_id FROM backwave.workflow_edges e
                 JOIN bw_segments s ON s.workflow_id = e.workflow_id)
             SELECT {MemberColumns}, CAST(CASE WHEN g.child_id IS NULL THEN 0 ELSE 1 END AS bit),
                 CASE WHEN j.state = {(int)JobState.Succeeded} THEN j.output END, s.run_id
             FROM bw_segments s
             JOIN backwave.jobs j ON j.workflow_id = s.workflow_id
             LEFT JOIN bw_gated g ON g.workflow_id = j.workflow_id AND g.child_id = j.job_id
             ORDER BY j.workflow_id, j.[sequence]
             """,
            connection);
        command.Parameters.Add("runs", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ids);
        var members = new List<RunMember>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            members.Add(new RunMember(
                reader.GetGuid(MemberColumnCount + 2), ReadJob(reader), reader.GetBoolean(MemberColumnCount),
                reader.IsDBNull(MemberColumnCount + 1) ? (ReadOnlyMemory<byte>?)null : reader.GetFieldValue<byte[]>(MemberColumnCount + 1)));
        }
        return members;
    }

    private static readonly string MemberColumns = string.Join(", ", JobColumns.Split(',').Select(column => "j." + column.Trim()));

    private static readonly int MemberColumnCount = JobColumns.Split(',').Length;

    /// <inheritdoc/>
    public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => MarkAsync(runIds, "s.dirty_version = s.dirty_version + 1", "", cancellationToken);

    /// <inheritdoc/>
    public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => MarkAsync(
            runIds, $"s.stale_from = {DateTimeOffset.MinValue.UtcTicks}", " WHERE s.dirty = 0 AND s.ended_at IS NULL", cancellationToken);

    private async ValueTask MarkAsync(IReadOnlyCollection<Guid> runIds, string set, string filter, CancellationToken cancellationToken)
    {
        var ids = RunSummaryArguments.MarkIds(runIds, options.Bounds);
        if (ids.Length == 0)
        {
            return;
        }
        // Every mark locks its rows in one order, so two marks that share rows never deadlock. The ids go in SQL Server's
        // uniqueidentifier order, the primary key's, so a plan that sorts them before the seeks locks in the same order.
        // OPENJSON gives the optimizer no row count, so INNER LOOP JOIN pins one primary-key seek per id.
        Array.Sort(ids, static (a, b) => new SqlGuid(a).CompareTo(new SqlGuid(b)));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            UPDATE s SET {set}
            FROM OPENJSON(@ids) WITH (run_id uniqueidentifier '$') d
            INNER LOOP JOIN backwave.agent_runs s ON s.run_id = d.run_id{filter}
            """,
            connection);
        command.Parameters.Add("ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ids);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            $"""
             DELETE u FROM backwave.agent_runs u
             WHERE u.run_id = @runId
               AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a {RunIndexRowsNow} WHERE a.run_id = u.run_id)
             """,
            connection);
        delete.Parameters.Add("runId", SqlDbType.UniqueIdentifier).Value = runId;
        if (await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
        {
            return true;
        }
        await using var touch = Cmd("UPDATE backwave.agent_runs SET refreshed_at = @now WHERE run_id = @runId", connection);
        touch.Parameters.Add("runId", SqlDbType.UniqueIdentifier).Value = runId;
        touch.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
        await touch.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var take = RunSummaryArguments.PageSize(query.Limit, options.Bounds);
        // No row holds a longer agent, and the sized OPENJSON column would cut one down to a row's.
        string[]? agents = query.Agents is null ? null : [.. query.Agents.Where(a => a.Length <= GovernanceTextColumnLength).Distinct()];
        if (agents is { Length: 0 })
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var ofAgents = agents is null
            ? ""
            : $"""
               AND EXISTS (SELECT 1 FROM OPENJSON(@agents) WITH (agent nvarchar({GovernanceTextColumnLength}) '$') g
                           WHERE {SameText("s.agent", "g.agent COLLATE Latin1_General_100_BIN2")})
               """;
        // Each group is one UPDATE through a TOP ... ORDER BY CTE, so the rows it picks are the rows it sets and returns,
        // and each commits on its own. READPAST skips a row that another claim or write holds instead of waiting for it,
        // and TOP reads on past it. OUTPUT returns its rows in no order, so they go through a table variable and come
        // back sorted.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
             DECLARE @bw_claimed TABLE (
                 grp int NOT NULL, run_id uniqueidentifier NOT NULL, agent nvarchar({GovernanceTextColumnLength}) NOT NULL,
                 dirty_version bigint NOT NULL, since bigint NOT NULL);
             DECLARE @bw_left int;
             WITH bw_dirty AS (
                 SELECT TOP (@take) s.run_id, s.agent, s.dirty_version, s.refreshed_at
                 FROM backwave.agent_runs s WITH (UPDLOCK, READPAST, ROWLOCK)
                 WHERE s.dirty = 1 AND s.refreshed_at < @refreshedBefore {ofAgents}
                 ORDER BY s.refreshed_at, s.run_id)
             UPDATE bw_dirty SET refreshed_at = @now
             OUTPUT 0, inserted.run_id, inserted.agent, inserted.dirty_version, deleted.refreshed_at
             INTO @bw_claimed (grp, run_id, agent, dirty_version, since);
             SET @bw_left = @take - @@ROWCOUNT;
             WITH bw_stale AS (
                 SELECT TOP (@bw_left) s.run_id, s.agent, s.dirty_version, s.refreshed_at, s.stale_from
                 FROM backwave.agent_runs s WITH (UPDLOCK, READPAST, ROWLOCK)
                 WHERE s.dirty = 0 AND s.ended_at IS NULL AND s.stale_from IS NOT NULL AND s.stale_from < @staleBefore {ofAgents}
                 ORDER BY s.stale_from, s.run_id)
             UPDATE bw_stale SET refreshed_at = @now, stale_from = @now
             OUTPUT 1, inserted.run_id, inserted.agent, inserted.dirty_version, deleted.stale_from
             INTO @bw_claimed (grp, run_id, agent, dirty_version, since);
             SELECT run_id, agent, dirty_version FROM @bw_claimed ORDER BY grp, since, run_id;
             """,
            connection);
        command.Parameters.Add("take", SqlDbType.Int).Value = take;
        command.Parameters.Add("refreshedBefore", SqlDbType.BigInt).Value = query.RefreshedBefore.UtcTicks;
        command.Parameters.Add("staleBefore", SqlDbType.BigInt).Value = query.StaleBefore.UtcTicks;
        command.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
        if (agents is not null)
        {
            command.Parameters.Add("agents", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(agents);
        }
        var rows = new List<DirtyRunSummary>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new DirtyRunSummary(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2)));
        }
        return rows;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var take = RunSummaryArguments.PageSize(query.Limit, options.Bounds);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var (where, parameters) = RunSummaryWhere(query.Filter);
        // The keyset in SQL Server's uniqueidentifier order, the order of ORDER BY run_id. The leading bound gives the
        // index a range to seek to; the OR alone reads from the first row.
        var after = query.After is null
            ? ""
            : " AND s.started_at <= @afterStarted AND (s.started_at < @afterStarted OR (s.started_at = @afterStarted AND s.run_id < @afterRun))";
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
             SELECT TOP (@take) {RunSummaryColumns} FROM backwave.agent_runs s
             WHERE {where}{after}
             ORDER BY s.started_at DESC, s.run_id DESC
             """,
            connection);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add("take", SqlDbType.Int).Value = take;
        if (query.After is { } cursor)
        {
            command.Parameters.Add("afterStarted", SqlDbType.BigInt).Value = cursor.StartedAt.UtcTicks;
            command.Parameters.Add("afterRun", SqlDbType.UniqueIdentifier).Value = cursor.RunId;
        }
        var rows = new List<RunSummaryRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadRunSummaryRow(reader));
        }
        return rows;
    }

    /// <inheritdoc/>
    public async ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var (sql, parameters) = CountStatement(filter);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(sql, connection);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add("limit", SqlDbType.BigInt).Value = limit;
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // A count with attributes reads the first attribute's index rows and probes the summary row of each one's segment,
    // so it costs the rows it reads up to the limit. Written as a semi-join, the optimizer can read the whole table
    // into a hash join once the attribute is common.
    private static (string Sql, SqlParameter[] Parameters) CountStatement(RunSummaryFilter filter)
    {
        if (filter.Attributes.Count == 0)
        {
            var (where, parameters) = RunSummaryWhere(filter);
            return ($"SELECT COUNT_BIG(*) FROM (SELECT TOP (@limit) 1 AS one FROM backwave.agent_runs s WHERE {where}) c", parameters);
        }
        var driver = filter.Attributes[0];
        var (probe, probeParameters) = RunSummaryWhere(filter with { Attributes = [.. filter.Attributes.Skip(1)] });
        return (
            $"""
             SELECT COUNT_BIG(*) FROM (
                 SELECT TOP (@limit) 1 AS one FROM backwave.agent_run_attributes d
                 CROSS APPLY (SELECT TOP (1) 1 AS one FROM backwave.agent_runs s WHERE s.segment_id = d.workflow_id AND {probe}) m
                 WHERE {SameText("d.[key]", "@dk")} AND {SameText("d.[value]", "@dv")}) c
             """,
            [
                .. probeParameters,
                new SqlParameter("dk", SqlDbType.NVarChar, RunAttribute.MaxKeyLength) { Value = driver.Key },
                new SqlParameter("dv", SqlDbType.NVarChar, RunAttribute.MaxValueLength) { Value = driver.Value },
            ]);
    }

    private const string InsertRunSummary =
        """
        INSERT INTO backwave.agent_runs (run_id, segment_id, agent, version, principal, subject, parent_run_id, status,
            wait_reason, waiting_since, attention, failure_reason, node_executions, started_at, ended_at,
            dirty_version, clean_version, refreshed_at)
        VALUES (@runId, @segment, @agent, @definitionVersion, @principal, @subject, @parent, @status,
            @waitReason, @waitingSince, @attention, @failureReason, @nodeExecutions, @startedAt, @endedAt,
            1, 0, @now);
        """;

    // In a SERIALIZABLE transaction a DELETE of a run id with no row locks the key range up to the next run's row until
    // the caller commits, so the start inserts first and deletes only the row that a duplicate key finds. With
    // XACT_ABORT off the failed INSERT rolls back alone, and the delete and the second INSERT run in the same
    // transaction.
    private async Task ReplaceRunSummaryAsync(
        SqlConnection connection, SqlTransaction transaction, RunSummaryValues summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var replace = Cmd(
            $"""
             BEGIN TRY
                 {InsertRunSummary}
             END TRY
             BEGIN CATCH
                 IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                 DELETE FROM backwave.agent_runs WHERE run_id = @runId;
                 {InsertRunSummary}
             END CATCH;
             """,
            connection, transaction);
        AddRunSummaryValues(replace, summary);
        replace.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
        await replace.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddRunSummaryValues(SqlCommand command, RunSummaryValues summary)
    {
        command.Parameters.Add("runId", SqlDbType.UniqueIdentifier).Value = summary.RunId;
        command.Parameters.Add("segment", SqlDbType.UniqueIdentifier).Value = summary.Segment;
        command.Parameters.Add("agent", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = summary.Agent;
        command.Parameters.Add("definitionVersion", SqlDbType.Int).Value = summary.Version;
        command.Parameters.Add("principal", SqlDbType.NVarChar, -1).Value = (object?)summary.Principal ?? DBNull.Value;
        command.Parameters.Add("subject", SqlDbType.NVarChar, -1).Value = (object?)summary.Subject ?? DBNull.Value;
        command.Parameters.Add("parent", SqlDbType.UniqueIdentifier).Value = (object?)summary.ParentRunId ?? DBNull.Value;
        command.Parameters.Add("status", SqlDbType.Int).Value = summary.Status;
        command.Parameters.Add("waitReason", SqlDbType.Int).Value = (object?)summary.WaitReason ?? DBNull.Value;
        command.Parameters.Add("waitingSince", SqlDbType.BigInt).Value = (object?)summary.WaitingSince?.UtcTicks ?? DBNull.Value;
        command.Parameters.Add("attention", SqlDbType.Bit).Value = summary.Attention;
        command.Parameters.Add("failureReason", SqlDbType.NVarChar, -1).Value = (object?)summary.FailureReason ?? DBNull.Value;
        command.Parameters.Add("nodeExecutions", SqlDbType.Int).Value = summary.NodeExecutions;
        command.Parameters.Add("startedAt", SqlDbType.BigInt).Value = summary.StartedAt.UtcTicks;
        command.Parameters.Add("endedAt", SqlDbType.BigInt).Value = (object?)summary.EndedAt?.UtcTicks ?? DBNull.Value;
    }

    private static (string Where, SqlParameter[] Parameters) RunSummaryWhere(RunSummaryFilter filter)
    {
        var clauses = new List<string>();
        var parameters = new List<SqlParameter>();
        if (filter.Agent is { } agent)
        {
            // No row holds a longer agent, and the sized parameter would cut one down to a row's.
            if (agent.Length > GovernanceTextColumnLength)
            {
                clauses.Add("1 = 0");
            }
            else
            {
                clauses.Add(SameText("s.agent", "@agent"));
                parameters.Add(new SqlParameter("agent", SqlDbType.NVarChar, GovernanceTextColumnLength) { Value = agent });
            }
        }
        if (filter.Status is { } status)
        {
            clauses.Add("s.status = @status");
            parameters.Add(new SqlParameter("status", SqlDbType.Int) { Value = status });
        }
        // Literal predicates, so the optimizer can match the filtered indexes.
        if (filter.WaitReason is { } waitReason)
        {
            clauses.Add("s.wait_reason IS NOT NULL AND s.wait_reason = @waitReason");
            parameters.Add(new SqlParameter("waitReason", SqlDbType.Int) { Value = waitReason });
        }
        if (filter.Attention)
        {
            clauses.Add("s.attention = 1");
        }
        if (filter.ParentRunId is { } parent)
        {
            clauses.Add("s.parent_run_id IS NOT NULL AND s.parent_run_id = @parent");
            parameters.Add(new SqlParameter("parent", SqlDbType.UniqueIdentifier) { Value = parent });
        }
        for (var i = 0; i < filter.Attributes.Count; i++)
        {
            clauses.Add(
                $"EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE {SameText("a.[key]", $"@k{i}")} " +
                $"AND {SameText("a.[value]", $"@v{i}")} AND a.workflow_id = s.segment_id)");
            parameters.Add(new SqlParameter($"k{i}", SqlDbType.NVarChar, RunAttribute.MaxKeyLength) { Value = filter.Attributes[i].Key });
            parameters.Add(new SqlParameter($"v{i}", SqlDbType.NVarChar, RunAttribute.MaxValueLength) { Value = filter.Attributes[i].Value });
        }
        return (clauses.Count == 0 ? "1 = 1" : string.Join(" AND ", clauses), [.. parameters]);
    }

    private static RunSummaryRow ReadRunSummaryRow(SqlDataReader reader) => new(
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
            Attention = reader.GetBoolean(10),
            FailureReason = reader.IsDBNull(11) ? null : reader.GetString(11),
            NodeExecutions = reader.GetInt32(12),
            StartedAt = Instant(reader.GetInt64(13)),
            EndedAt = reader.IsDBNull(14) ? null : Instant(reader.GetInt64(14)),
        },
        Instant(reader.GetInt64(15)));
}
