using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IAgentRunSummaryStore
{
    private const string RunSummaryColumns =
        "s.run_id, s.segment_id, s.agent, s.version, s.principal, s.subject, s.parent_run_id, s.status, s.wait_reason, " +
        "s.waiting_since, s.attention, s.failure_reason, s.node_executions, s.started_at, s.ended_at, s.refreshed_at, " +
        "s.budget_hold_effect, s.budget_hold_scope_key, s.budget_hold_scope_value, s.budget_hold_unit, s.budget_hold_bound, s.budget_hold_since";

    // The keys of the two expression indexes, NULL on every row outside the group, so each index holds only its group.
    private const string DirtyRefreshedAt = "CASE WHEN s.dirty_version > s.clean_version THEN s.refreshed_at END";
    private const string DirtyRunId = "CASE WHEN s.dirty_version > s.clean_version THEN s.run_id END";
    private const string LiveStaleFrom =
        "CASE WHEN s.ended_at IS NULL AND s.dirty_version = s.clean_version AND s.stale_from IS NOT NULL THEN s.stale_from END";
    private const string LiveRunId =
        "CASE WHEN s.ended_at IS NULL AND s.dirty_version = s.clean_version AND s.stale_from IS NOT NULL THEN s.run_id END";

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
        IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        RunSummaryArguments.RequireValidWrites(writes, options.Bounds);
        if (writes.Count == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var accepted = new bool[writes.Count];
        for (var i = 0; i < writes.Count; i++)
        {
            accepted[i] = await CommitOneWriteAsync(connection, writes[i], now, cancellationToken).ConfigureAwait(false);
        }
        return accepted;
    }

    private async ValueTask<bool> CommitOneWriteAsync(
        OracleConnection connection, RunSummaryWrite write, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            UPDATE backwave.agent_runs
            SET segment_id = :segment, agent = :agent, version = :definitionVersion, principal = :principal, subject = :subject,
                parent_run_id = :parent, status = :status, wait_reason = :waitReason, waiting_since = :waitingSince,
                attention = :attention, failure_reason = :failureReason, node_executions = :nodeExecutions,
                started_at = :startedAt, ended_at = :endedAt, clean_version = :readVersion, refreshed_at = :now,
                stale_from = :staleFrom, walk_from = :walkFrom, budget_hold_effect = :holdEffect, budget_hold_scope_key = :holdScopeKey,
                budget_hold_scope_value = :holdScopeValue, budget_hold_unit = :holdUnit, budget_hold_bound = :holdBound,
                budget_hold_since = :holdSince
            WHERE run_id = :runId AND (dirty_version = :readVersion OR clean_version < :readVersion) AND :readVersion <= dirty_version
            """,
            connection);
        AddRunSummaryValues(command, write.Summary);
        command.Parameters.Add(Long("readVersion", write.Version));
        command.Parameters.Add(Long("now", now.UtcTicks));
        command.Parameters.Add(LongN("staleFrom", RunSummaryArguments.StaleFrom(write.DueAt, now)?.UtcTicks));
        command.Parameters.Add(RawN("walkFrom", write.WalkFrom));
        // A hold's texts are never empty, so they are stored as they are.
        var hold = write.Summary.BudgetHold;
        command.Parameters.Add(StrN("holdEffect", hold?.Effect));
        command.Parameters.Add(StrN("holdScopeKey", hold?.ScopeKey));
        command.Parameters.Add(StrN("holdScopeValue", hold?.ScopeValue));
        command.Parameters.Add(StrN("holdUnit", hold?.Unit));
        command.Parameters.Add(LongN("holdBound", hold?.Bound));
        command.Parameters.Add(LongN("holdSince", hold?.Since.UtcTicks));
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
        // The output is read whatever the state and dropped below for a member that did not succeed, so the statement
        // puts no BLOB in an expression. Only a success writes an output, so few other members hold one.
        await using var command = Cmd(
            $"""
             WITH segments AS (
                 SELECT a.run_id, a.workflow_id FROM backwave.agent_run_attributes a
                 WHERE {InList("a.run_id", "r", ids.Length)}),
             gated AS (
                 SELECT DISTINCT e.workflow_id, e.child_id FROM backwave.workflow_edges e
                 JOIN segments s ON s.workflow_id = e.workflow_id)
             SELECT {MemberColumns}, CASE WHEN g.child_id IS NULL THEN 0 ELSE 1 END, j.output, s.run_id
             FROM segments s
             JOIN backwave.jobs j ON j.workflow_id = s.workflow_id
             LEFT JOIN gated g ON g.workflow_id = j.workflow_id AND g.child_id = j.job_id
             ORDER BY j.workflow_id, j.sequence
             """,
            connection);
        for (var i = 0; i < ids.Length; i++)
        {
            command.Parameters.Add(Raw($"r{i}", ids[i]));
        }
        var members = new List<RunMember>();
        await using var reader = await ExecuteLobReaderAsync(
            command, Math.Max(options.Bounds.MaxPayloadBytes, options.Bounds.MaxOutputBytes), LobFetchWindowRows, cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var job = ReadJob(reader);
            members.Add(new RunMember(
                ReadGuid(reader, MemberColumnCount + 2), job, reader.GetInt32(MemberColumnCount) != 0,
                job.State != JobState.Succeeded || reader.IsDBNull(MemberColumnCount + 1)
                    ? (ReadOnlyMemory<byte>?)null
                    : ReadBytes(reader, MemberColumnCount + 1)));
        }
        return members;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.MemberIds(jobIds, options.Bounds);
        if (ids.Length == 0)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // As in the read of a run's members, the output is read whatever the state and dropped below for a job that
        // did not succeed, so the statement puts no BLOB in an expression.
        await using var command = Cmd(
            $"""
             SELECT {MemberColumns}, j.output
             FROM backwave.jobs j
             WHERE {InList("j.job_id", "r", ids.Length)} AND j.workflow_id IS NOT NULL
             """,
            connection);
        for (var i = 0; i < ids.Length; i++)
        {
            command.Parameters.Add(Raw($"r{i}", ids[i]));
        }
        var members = new List<MemberRead>();
        await using var reader = await ExecuteLobReaderAsync(
            command, Math.Max(options.Bounds.MaxPayloadBytes, options.Bounds.MaxOutputBytes), LobFetchWindowRows, cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var job = ReadJob(reader);
            members.Add(new MemberRead(
                job,
                job.State != JobState.Succeeded || reader.IsDBNull(MemberColumnCount) ? (ReadOnlyMemory<byte>?)null : ReadBytes(reader, MemberColumnCount)));
        }
        return members;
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
        var ids = RunSummaryArguments.MarkIds(runIds, options.Bounds);
        if (ids.Length == 0)
        {
            return;
        }
        // Every mark locks its rows in one order, so two marks that share rows never deadlock.
        Array.Sort(ids);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var slice in ids.Chunk(MaxInListIds))
        {
            await using var command = Cmd(
                $"UPDATE backwave.agent_runs SET {set} WHERE run_id IN ({ParameterList("r", slice.Length)}){filter}",
                connection);
            AddIdList(command, "r", slice);
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            """
            DELETE FROM backwave.agent_runs u
            WHERE u.run_id = :runId
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = u.run_id)
            """,
            connection);
        delete.Parameters.Add(Raw("runId", runId));
        if (await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
        {
            return true;
        }
        await using var touch = Cmd("UPDATE backwave.agent_runs SET refreshed_at = :now WHERE run_id = :runId", connection);
        touch.Parameters.Add(Long("now", now.UtcTicks));
        touch.Parameters.Add(Raw("runId", runId));
        await touch.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var take = RunSummaryArguments.PageSize(query.Limit, options.Bounds);
        string[]? agents = query.Agents is null ? null : [.. query.Agents.Where(FitsTheAgentColumn).Distinct()];
        if (agents is { Length: 0 })
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var dirty = await LockClaimGroupAsync(
            connection, transaction, DirtyRefreshedAt, DirtyRunId, query.RefreshedBefore, agents, take, cancellationToken).ConfigureAwait(false);
        List<DirtyRunSummary> stale = dirty.Count < take
            ? await LockClaimGroupAsync(connection, transaction, LiveStaleFrom, LiveRunId, query.StaleBefore, agents, take - dirty.Count, cancellationToken)
                .ConfigureAwait(false)
            : [];
        await StampClaimedAsync(connection, transaction, dirty, "refreshed_at = :now", now, cancellationToken).ConfigureAwait(false);
        await StampClaimedAsync(connection, transaction, stale, "refreshed_at = :now, stale_from = :now", now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [.. dirty, .. stale];
    }

    private async Task StampClaimedAsync(
        OracleConnection connection, OracleTransaction transaction, List<DirtyRunSummary> rows, string set, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var slice in rows.Chunk(MaxInListIds))
        {
            await using var stamp = Cmd(
                $"UPDATE backwave.agent_runs SET {set} WHERE run_id IN ({ParameterList("r", slice.Length)})", connection, transaction);
            stamp.Parameters.Add(Long("now", now.UtcTicks));
            AddIdList(stamp, "r", [.. slice.Select(row => row.RunId)]);
            await stamp.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Oracle refuses FOR UPDATE at a query level that limits its rows, so, as the job claim does, the inner query picks
    // the group's first rows and the outer one locks them FOR UPDATE SKIP LOCKED. SKIP LOCKED leaves out a row that
    // another transaction holds, and a row it leaves out is not replaced, so a claim can return fewer rows than the
    // group holds. The outer level repeats the group's test, so a row that another claim took after this statement
    // began is left out too.
    private async Task<List<DirtyRunSummary>> LockClaimGroupAsync(
        OracleConnection connection, OracleTransaction transaction, string since, string runId, DateTimeOffset before,
        string[]? agents, int take, CancellationToken cancellationToken)
    {
        var ofAgents = agents is null ? "" : $" AND {AgentIn(agents.Length)}";
        await using var command = Cmd(
            $"""
             SELECT s.run_id, s.agent, s.dirty_version, s.walk_from FROM backwave.agent_runs s
             WHERE {since} < :cutoff AND s.run_id IN (
                 SELECT run_id FROM (
                     SELECT s.run_id FROM backwave.agent_runs s
                     WHERE {since} < :cutoff{ofAgents}
                     ORDER BY {since}, {runId})
                 WHERE ROWNUM <= :take)
             ORDER BY {since}, {runId}
             FOR UPDATE SKIP LOCKED
             """,
            connection, transaction);
        command.Parameters.Add(Long("cutoff", before.UtcTicks));
        command.Parameters.Add(Int("take", take));
        if (agents is not null)
        {
            for (var i = 0; i < agents.Length; i++)
            {
                command.Parameters.Add(Str($"a{i}", agents[i]));
            }
        }
        var rows = new List<DirtyRunSummary>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new DirtyRunSummary(ReadGuid(reader, 0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : ReadGuid(reader, 3)));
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
        // The keyset in the byte order of the RAW id, the order of ORDER BY run_id. The leading bound gives the index a
        // range to scan from; the OR alone reads from the first row.
        var after = query.After is null
            ? ""
            : " AND s.started_at <= :afterStarted AND (s.started_at < :afterStarted OR (s.started_at = :afterStarted AND s.run_id < :afterRun))";
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
             SELECT {RunSummaryColumns} FROM backwave.agent_runs s
             WHERE {where}{after}
             ORDER BY s.started_at DESC, s.run_id DESC
             FETCH FIRST :take ROWS ONLY
             """,
            connection);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add(Int("take", take));
        if (query.After is { } cursor)
        {
            command.Parameters.Add(Long("afterStarted", cursor.StartedAt.UtcTicks));
            command.Parameters.Add(Raw("afterRun", cursor.RunId));
        }
        var rows = new List<RunSummaryRow>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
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
        command.Parameters.Add(Long("limit", limit));
        return Convert.ToInt64(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var (sql, parameters) = GroupCountStatement(filter);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(sql, connection);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add(Long("limit", limit));
        var groups = new List<RunSummaryGroupCount>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            groups.Add(new(
                reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetInt32(2) == 1, Convert.ToInt64(reader.GetValue(3))));
        }
        return groups;
    }

    internal static (string Sql, OracleParameter[] Parameters) CountStatement(RunSummaryFilter filter)
    {
        var (matched, parameters) = MatchedStatement(filter, "1 AS one");
        return ($"SELECT COUNT(*) FROM ({matched})", parameters);
    }

    internal static (string Sql, OracleParameter[] Parameters) GroupCountStatement(RunSummaryFilter filter)
    {
        var (matched, parameters) = MatchedStatement(filter, "s.status, s.wait_reason, s.attention");
        return ($"SELECT c.status, c.wait_reason, c.attention, COUNT(*) FROM ({matched}) c GROUP BY c.status, c.wait_reason, c.attention", parameters);
    }

    private static bool ReadsTheSummariesFirst(RunSummaryFilter filter) => filter.Attributes.Count == 0 || filter.ParentRunId is not null;

    // Not a semi-join: Oracle can run a semi-join as a hash join, which reads the whole table once the attribute is
    // common. CROSS APPLY with FETCH FIRST 1 keeps the read at the attribute rows it takes, up to :limit.
    private static (string Sql, OracleParameter[] Parameters) MatchedStatement(RunSummaryFilter filter, string columns)
    {
        if (ReadsTheSummariesFirst(filter))
        {
            var (where, parameters) = RunSummaryWhere(filter);
            return ($"SELECT {columns} FROM backwave.agent_runs s WHERE {where} FETCH FIRST :limit ROWS ONLY", parameters);
        }
        var driver = filter.Attributes[0];
        var (probe, probeParameters) = RunSummaryWhere(filter with { Attributes = [.. filter.Attributes.Skip(1)] });
        return (
            $"""
             SELECT m.* FROM backwave.agent_run_attributes d
             CROSS APPLY (SELECT {columns} FROM backwave.agent_runs s WHERE s.segment_id = d.workflow_id AND {probe} FETCH FIRST 1 ROWS ONLY) m
             WHERE NLSSORT(d.key, 'NLS_SORT=BINARY') = NLSSORT(:dk, 'NLS_SORT=BINARY') AND NLSSORT(d.value, 'NLS_SORT=BINARY') = NLSSORT(:dv, 'NLS_SORT=BINARY')
             FETCH FIRST :limit ROWS ONLY
             """,
            [.. probeParameters, Str("dk", driver.Key), Str("dv", driver.Value)]);
    }

    private async Task ReplaceRunSummaryAsync(
        OracleConnection connection, OracleTransaction transaction, RunSummaryValues summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var delete = Cmd("DELETE FROM backwave.agent_runs WHERE run_id = :runId", connection, transaction))
        {
            delete.Parameters.Add(Raw("runId", summary.RunId));
            await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await using var insert = Cmd(
            """
            INSERT INTO backwave.agent_runs (run_id, segment_id, agent, version, principal, subject, parent_run_id, status,
                wait_reason, waiting_since, attention, failure_reason, node_executions, started_at, ended_at,
                dirty_version, clean_version, refreshed_at)
            VALUES (:runId, :segment, :agent, :definitionVersion, :principal, :subject, :parent, :status,
                :waitReason, :waitingSince, :attention, :failureReason, :nodeExecutions, :startedAt, :endedAt,
                1, 0, :now)
            """,
            connection, transaction);
        AddRunSummaryValues(insert, summary);
        insert.Parameters.Add(Long("now", now.UtcTicks));
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The agent is never empty, so it is stored as it is; the nullable texts take the CHR(1) encoding of "".
    private static void AddRunSummaryValues(OracleCommand command, RunSummaryValues summary)
    {
        command.Parameters.Add(Raw("runId", summary.RunId));
        command.Parameters.Add(Raw("segment", summary.Segment));
        command.Parameters.Add(Str("agent", summary.Agent));
        command.Parameters.Add(Int("definitionVersion", summary.Version));
        command.Parameters.Add(StrN("principal", EncodeText(summary.Principal)));
        command.Parameters.Add(StrN("subject", EncodeText(summary.Subject)));
        command.Parameters.Add(RawN("parent", summary.ParentRunId));
        command.Parameters.Add(Int("status", summary.Status));
        command.Parameters.Add(IntN("waitReason", summary.WaitReason));
        command.Parameters.Add(LongN("waitingSince", summary.WaitingSince?.UtcTicks));
        command.Parameters.Add(Int("attention", summary.Attention ? 1 : 0));
        command.Parameters.Add(StrN("failureReason", EncodeText(summary.FailureReason)));
        command.Parameters.Add(Int("nodeExecutions", summary.NodeExecutions));
        command.Parameters.Add(Long("startedAt", summary.StartedAt.UtcTicks));
        command.Parameters.Add(LongN("endedAt", summary.EndedAt?.UtcTicks));
    }

    private static bool FitsTheAgentColumn(string agent) => agent.Length <= GovernanceTextColumnLength;

    private static string AgentIn(int count) => InList("NLSSORT(s.agent, 'NLS_SORT=BINARY')", "a", count, binaryText: true);

    private static string InList(string column, string prefix, int count, bool binaryText = false)
        => "(" + string.Join(
            " OR ",
            Enumerable.Range(0, count).Chunk(MaxInListIds).Select(chunk => $"{column} IN ({string.Join(", ", chunk.Select(i => binaryText ? $"NLSSORT(:{prefix}{i}, 'NLS_SORT=BINARY')" : $":{prefix}{i}"))})")) + ")";

    private static (string Where, OracleParameter[] Parameters) RunSummaryWhere(RunSummaryFilter filter)
    {
        var clauses = new List<string>();
        var parameters = new List<OracleParameter>();
        if (filter.Agent is { } agent)
        {
            if (!FitsTheAgentColumn(agent))
            {
                clauses.Add("1 = 0");
            }
            else
            {
                clauses.Add("NLSSORT(s.agent, 'NLS_SORT=BINARY') = NLSSORT(:agent, 'NLS_SORT=BINARY')");
                parameters.Add(Str("agent", agent));
            }
        }
        if (filter.Status is { } status)
        {
            clauses.Add("s.status = :status");
            parameters.Add(Int("status", status));
        }
        if (filter.WaitReason is { } waitReason)
        {
            clauses.Add("s.wait_reason = :waitReason");
            parameters.Add(Int("waitReason", waitReason));
        }
        if (filter.Attention)
        {
            clauses.Add("s.attention = 1");
        }
        if (filter.ParentRunId is { } parent)
        {
            clauses.Add("s.parent_run_id = :parent");
            parameters.Add(Raw("parent", parent));
        }
        // Unnested, the probe becomes a hash join over every attribute row of the tenant, though a parent has few children.
        var probe = filter.ParentRunId is null ? "SELECT" : "SELECT /*+ NO_UNNEST */";
        for (var i = 0; i < filter.Attributes.Count; i++)
        {
            clauses.Add(
                $"EXISTS ({probe} 1 FROM backwave.agent_run_attributes a WHERE NLSSORT(a.key, 'NLS_SORT=BINARY') = NLSSORT(:k{i}, 'NLS_SORT=BINARY') AND NLSSORT(a.value, 'NLS_SORT=BINARY') = NLSSORT(:v{i}, 'NLS_SORT=BINARY') " +
                "AND a.workflow_id = s.segment_id)");
            parameters.Add(Str($"k{i}", filter.Attributes[i].Key));
            parameters.Add(Str($"v{i}", filter.Attributes[i].Value));
        }
        return (clauses.Count == 0 ? "1 = 1" : string.Join(" AND ", clauses), [.. parameters]);
    }

    private static RunSummaryRow ReadRunSummaryRow(OracleDataReader reader) => new(
        new RunSummaryValues
        {
            RunId = ReadGuid(reader, 0),
            Segment = ReadGuid(reader, 1),
            Agent = reader.GetString(2),
            Version = reader.GetInt32(3),
            Principal = reader.IsDBNull(4) ? null : DecodeTag(reader.GetString(4)),
            Subject = reader.IsDBNull(5) ? null : DecodeTag(reader.GetString(5)),
            ParentRunId = reader.IsDBNull(6) ? null : ReadGuid(reader, 6),
            Status = reader.GetInt32(7),
            WaitReason = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            WaitingSince = reader.IsDBNull(9) ? null : Instant(reader.GetInt64(9)),
            Attention = reader.GetInt32(10) == 1,
            FailureReason = reader.IsDBNull(11) ? null : DecodeTag(reader.GetString(11)),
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
