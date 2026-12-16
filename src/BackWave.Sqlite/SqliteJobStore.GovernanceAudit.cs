using System.Data.Common;
using System.Text;
using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

// The governance audit has no commit horizon. A record takes its sequence when it is inserted, inside a write
// that holds the database write lock to its commit, so no record commits after one with a higher sequence, and
// a rolled-back insert gives its sequence back. An export claim is a write too, so it reads every record that
// committed before it and none that is still open.
public sealed partial class SqliteJobStore : IGovernanceAuditStore
{
    private const string RecordColumns =
        "a.sequence, a.recorded_at, a.record_id, a.kind, a.run_id, a.segment_id, a.execution_id, a.attempt, a.action_id, "
        + "a.related_id, a.actor_kind, a.actor, a.subject, a.agent, a.definition_version, a.deployment, a.capability, a.effect, "
        + "a.resource, a.policy_version, a.decision, a.outcome, a.reason_code, a.action_hash, a.approval_id, a.control_epoch, "
        + "a.detail, "
        + "(SELECT json_group_array(json_array(r.key, r.value)) FROM backwave_agent_audit_run_attributes r WHERE r.run_id = a.run_id)";

    private const string GovernanceHoldColumns =
        "h.hold_id, h.scope_kind, h.scope_key, h.scope_value, h.actor, h.reason, h.placed_at, h.released_at, h.released_by";

    private const string ExporterColumns = "exporter_id, cursor_pos, lease_owner, lease_expiry";

    /// <inheritdoc/>
    public async ValueTask<GovernanceWriteResult> RecordDecisionAsync(
        GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.ExecutionId is null || decision.Attempt is null || decision.ControlEpoch is null)
        {
            throw new ArgumentException("A decision record names its execution, its attempt, and the control epoch it was decided under.", nameof(decision));
        }
        RequireWritable(decision);
        return await InWriteTransactionAsync(
            transaction,
            async (connection, ownOrCaller, _) =>
            {
                var result = await RecordDecisionCoreAsync(connection, ownOrCaller, decision, now, cancellationToken).ConfigureAwait(false);
                return (result, result == GovernanceWriteResult.Recorded);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceWriteResult> RecordDecisionCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        bool live, recorded, epochMoved, approvalUsed;
        await using (var facts = Cmd(
            $"""
            SELECT EXISTS (SELECT 1 FROM backwave_jobs
                           WHERE job_id = $executionId AND state = {(int)JobState.Leased} AND attempt = $attempt
                             AND lease_expiry > $leaseNow),
                   EXISTS (SELECT 1 FROM backwave_agent_audit WHERE record_id = $recordId),
                   (SELECT epoch FROM backwave_agent_control_epoch) <> $controlEpoch,
                   EXISTS (SELECT 1 FROM backwave_agent_audit_approvals WHERE approval_id = $approvalId AND action_id IS NOT $actionId)
            """,
            connection, transaction))
        {
            facts.Parameters.AddWithValue("$executionId", SqliteValueCodec.ToText(decision.ExecutionId!.Value));
            facts.Parameters.AddWithValue("$attempt", decision.Attempt!.Value);
            facts.Parameters.AddWithValue("$leaseNow", SqliteValueCodec.ToTicks(now));
            facts.Parameters.AddWithValue("$recordId", SqliteValueCodec.ToText(decision.RecordId));
            facts.Parameters.AddWithValue("$controlEpoch", decision.ControlEpoch!.Value);
            facts.Parameters.AddWithValue("$approvalId", IdOrNull(decision.ApprovalId));
            facts.Parameters.AddWithValue("$actionId", IdOrNull(decision.ActionId));
            await using var reader = await facts.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            (live, recorded, epochMoved, approvalUsed) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3));
        }
        var result = Decided(live, recorded, epochMoved, approvalUsed);
        if (result != GovernanceWriteResult.Recorded)
        {
            return result;
        }
        if (decision.ApprovalId is { } approvalId)
        {
            await using var approval = Cmd(
                """
                INSERT INTO backwave_agent_audit_approvals (approval_id, action_id) VALUES ($approvalId, $actionId)
                ON CONFLICT (approval_id) DO NOTHING
                """,
                connection, transaction);
            approval.Parameters.AddWithValue("$approvalId", SqliteValueCodec.ToText(approvalId));
            approval.Parameters.AddWithValue("$actionId", IdOrNull(decision.ActionId));
            await approval.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await InsertGovernanceRecordsAsync(connection, transaction, [decision], now, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static GovernanceWriteResult Decided(bool live, bool recorded, bool epochMoved, bool approvalUsed)
        => !live ? GovernanceWriteResult.AttemptNotLive
            : recorded ? GovernanceWriteResult.AlreadyRecorded
            : epochMoved ? GovernanceWriteResult.EpochMoved
            : approvalUsed ? GovernanceWriteResult.ApprovalUsed
            : GovernanceWriteResult.Recorded;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
        IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            RequireWritable(record);
        }
        var firsts = new HashSet<Guid>();
        GovernanceRecord[] distinct = [.. records.Where(r => firsts.Add(r.RecordId))];
        var inserted = await InWriteTransactionAsync(
            transaction,
            async (connection, ownOrCaller, _) => (await InsertGovernanceRecordsAsync(
                connection, ownOrCaller, distinct, now, cancellationToken).ConfigureAwait(false), true),
            cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<Guid>();
        return
        [
            .. records.Select(r => seen.Add(r.RecordId) && inserted.Contains(r.RecordId)
                ? GovernanceWriteResult.Recorded
                : GovernanceWriteResult.AlreadyRecorded),
        ];
    }

    // A record's detail is a BLOB, which a JSON parameter cannot carry on every engine the adapter supports.
    private async ValueTask<HashSet<Guid>> InsertGovernanceRecordsAsync(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<GovernanceRecord> records, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var inserted = new HashSet<Guid>();
        foreach (var record in records)
        {
            await using var insert = Cmd(
                """
                INSERT INTO backwave_agent_audit
                    (record_id, kind, recorded_at, run_id, segment_id, execution_id, attempt, action_id, related_id, actor_kind,
                     actor, subject, agent, definition_version, deployment, capability, effect, resource, policy_version,
                     decision, outcome, reason_code, action_hash, approval_id, control_epoch, detail)
                VALUES ($recordId, $kind, $now, $runId, $segmentId, $executionId, $attempt, $actionId, $relatedId, $actorKind,
                        $actor, $subject, $agent, $definitionVersion, $deployment, $capability, $effect, $resource, $policyVersion,
                        $decision, $outcome, $reasonCode, $actionHash, $approvalId, $controlEpoch, $detail)
                ON CONFLICT (record_id) DO NOTHING
                """,
                connection, transaction);
            insert.Parameters.AddWithValue("$recordId", SqliteValueCodec.ToText(record.RecordId));
            insert.Parameters.AddWithValue("$kind", (int)record.Kind);
            insert.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
            insert.Parameters.AddWithValue("$runId", IdOrNull(record.RunId));
            insert.Parameters.AddWithValue("$segmentId", IdOrNull(record.SegmentId));
            insert.Parameters.AddWithValue("$executionId", IdOrNull(record.ExecutionId));
            insert.Parameters.AddWithValue("$attempt", (object?)record.Attempt ?? DBNull.Value);
            insert.Parameters.AddWithValue("$actionId", IdOrNull(record.ActionId));
            insert.Parameters.AddWithValue("$relatedId", IdOrNull(record.RelatedId));
            insert.Parameters.AddWithValue("$actorKind", (object?)(int?)record.ActorKind ?? DBNull.Value);
            insert.Parameters.AddWithValue("$actor", (object?)record.Actor ?? DBNull.Value);
            insert.Parameters.AddWithValue("$subject", (object?)record.Subject ?? DBNull.Value);
            insert.Parameters.AddWithValue("$agent", (object?)record.Agent ?? DBNull.Value);
            insert.Parameters.AddWithValue("$definitionVersion", (object?)record.DefinitionVersion ?? DBNull.Value);
            insert.Parameters.AddWithValue("$deployment", (object?)record.Deployment ?? DBNull.Value);
            insert.Parameters.AddWithValue("$capability", (object?)record.Capability ?? DBNull.Value);
            insert.Parameters.AddWithValue("$effect", (object?)record.Effect ?? DBNull.Value);
            insert.Parameters.AddWithValue("$resource", (object?)record.Resource ?? DBNull.Value);
            insert.Parameters.AddWithValue("$policyVersion", (object?)record.PolicyVersion ?? DBNull.Value);
            insert.Parameters.AddWithValue("$decision", (object?)(int?)record.Decision ?? DBNull.Value);
            insert.Parameters.AddWithValue("$outcome", (object?)record.Outcome ?? DBNull.Value);
            insert.Parameters.AddWithValue("$reasonCode", (object?)record.ReasonCode ?? DBNull.Value);
            insert.Parameters.AddWithValue("$actionHash", (object?)record.ActionHash ?? DBNull.Value);
            insert.Parameters.AddWithValue("$approvalId", IdOrNull(record.ApprovalId));
            insert.Parameters.AddWithValue("$controlEpoch", (object?)record.ControlEpoch ?? DBNull.Value);
            insert.Parameters.AddWithValue("$detail", (object?)record.Detail ?? DBNull.Value);
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                inserted.Add(record.RecordId);
            }
        }

        var attributes = records
            .Where(r => inserted.Contains(r.RecordId))
            .SelectMany(r => r.RunAttributes.Select(a => new[] { SqliteValueCodec.ToText(r.RunId!.Value), a.Key, a.Value }))
            .ToArray();
        if (attributes.Length > 0)
        {
            await using var add = Cmd(
                """
                INSERT INTO backwave_agent_audit_run_attributes (run_id, key, value)
                SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]')
                FROM json_each($attributes) WHERE true
                ON CONFLICT (run_id, key, value) DO NOTHING
                """,
                connection, transaction);
            add.Parameters.AddWithValue("$attributes", JsonSerializer.Serialize(attributes));
            await add.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return inserted;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        GovernanceRecordQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampPage(query.Limit, nameof(query));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var conditions = new List<string> { "a.sequence > $after" };
        var parameters = new List<(string Name, object Value)> { ("$after", query.After), ("$limit", limit) };
        void Filter(Guid? id, string column, string name)
        {
            if (id is { } value)
            {
                conditions.Add($"a.{column} = {name}");
                parameters.Add((name, SqliteValueCodec.ToText(value)));
            }
        }
        Filter(query.RecordId, "record_id", "$recordId");
        Filter(query.RunId, "run_id", "$runId");
        Filter(query.ExecutionId, "execution_id", "$executionId");
        Filter(query.ActionId, "action_id", "$actionId");
        if (query.Kind is { } kind)
        {
            conditions.Add("a.kind = $kind");
            parameters.Add(("$kind", (int)kind));
        }
        if (query.Attributes.Count > 0)
        {
            conditions.Add(
                """
                a.run_id IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM json_each($attributes) q
                    WHERE NOT EXISTS (
                        SELECT 1 FROM backwave_agent_audit_run_attributes r
                        WHERE r.run_id = a.run_id AND r.key = json_extract(q.value, '$[0]') AND r.value = json_extract(q.value, '$[1]')))
                """);
            parameters.Add(("$attributes", JsonSerializer.Serialize(query.Attributes.Select(a => new[] { a.Key, a.Value }))));
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {RecordColumns} FROM backwave_agent_audit a
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY a.sequence
            LIMIT $limit
            """,
            connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return await ReadAllAsync(command, ReadRecordRow, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
        Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
    {
        var page = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {RecordColumns} FROM backwave_agent_audit a
            WHERE a.sequence > $after AND a.kind = 1 AND a.decision = 0
              {(executionId is null ? "" : "AND a.execution_id = $executionId")}
              AND NOT EXISTS (SELECT 1 FROM backwave_agent_audit o WHERE o.related_id = a.record_id AND o.kind IN (2, 3))
            ORDER BY a.sequence
            LIMIT $limit
            """,
            connection);
        command.Parameters.AddWithValue("$after", after);
        if (executionId is { } execution)
        {
            command.Parameters.AddWithValue("$executionId", SqliteValueCodec.ToText(execution));
        }
        command.Parameters.AddWithValue("$limit", page);
        return await ReadAllAsync(command, ReadRecordRow, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
        GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireWritable(hold);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            return await PlaceHoldCoreAsync(callerConnection, callerTransaction, hold, now, cancellationToken).ConfigureAwait(false);
        }
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var result = await PlaceHoldCoreAsync(connection, ownTransaction, hold, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldPlaceResult> PlaceHoldCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await TryPlaceHoldAsync(connection, transaction, hold, now, cancellationToken).ConfigureAwait(false))
        {
            return GovernanceHoldPlaceResult.Placed;
        }
        var existing = (await ReadHoldAsync(connection, transaction, hold.HoldId, cancellationToken).ConfigureAwait(false))!;
        return existing.Hold == hold ? GovernanceHoldPlaceResult.AlreadyPresent : GovernanceHoldPlaceResult.Conflict;
    }

    private async ValueTask<bool> TryPlaceHoldAsync(
        SqliteConnection connection, SqliteTransaction transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(
            """
            INSERT INTO backwave_agent_audit_holds (hold_id, scope_kind, scope_key, scope_value, actor, reason, placed_at)
            VALUES ($holdId, $scopeKind, $scopeKey, $scopeValue, $actor, $reason, $placedAt)
            ON CONFLICT (hold_id) DO NOTHING
            """,
            connection, transaction);
        var (kind, key, value) = HoldScopeColumns(hold.Scope);
        insert.Parameters.AddWithValue("$holdId", SqliteValueCodec.ToText(hold.HoldId));
        insert.Parameters.AddWithValue("$scopeKind", kind);
        insert.Parameters.AddWithValue("$scopeKey", key);
        insert.Parameters.AddWithValue("$scopeValue", (object?)value ?? DBNull.Value);
        insert.Parameters.AddWithValue("$actor", hold.Actor);
        insert.Parameters.AddWithValue("$reason", hold.Reason);
        insert.Parameters.AddWithValue("$placedAt", SqliteValueCodec.ToTicks(now));
        return await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
        Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor, $"the release of hold {holdId}");
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            return await ReleaseHoldAsync(callerConnection, callerTransaction, holdId, actor, now, cancellationToken).ConfigureAwait(false);
        }
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var result = await ReleaseHoldAsync(connection, ownTransaction, holdId, actor, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldReleaseResult> ReleaseHoldAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid holdId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using (var release = Cmd(
            """
            UPDATE backwave_agent_audit_holds SET released_at = $now, released_by = $actor
            WHERE hold_id = $holdId AND released_at IS NULL
            """,
            connection, transaction))
        {
            release.Parameters.AddWithValue("$holdId", SqliteValueCodec.ToText(holdId));
            release.Parameters.AddWithValue("$actor", actor);
            release.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
            if (await release.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                return GovernanceHoldReleaseResult.Released;
            }
        }
        await using var exists = Cmd("SELECT 1 FROM backwave_agent_audit_holds WHERE hold_id = $holdId", connection, transaction);
        exists.Parameters.AddWithValue("$holdId", SqliteValueCodec.ToText(holdId));
        return await exists.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is null
            ? GovernanceHoldReleaseResult.NotFound
            : GovernanceHoldReleaseResult.AlreadyReleased;
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHoldAsync(connection, transaction: null, holdId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceHoldRow?> ReadHoldAsync(
        SqliteConnection connection, SqliteTransaction? transaction, Guid holdId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {GovernanceHoldColumns} FROM backwave_agent_audit_holds h WHERE h.hold_id = $holdId", connection, transaction);
        command.Parameters.AddWithValue("$holdId", SqliteValueCodec.ToText(holdId));
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var hold = new GovernanceHold
        {
            HoldId = SqliteValueCodec.ToGuid(reader.GetString(0)),
            Scope = ReadHoldScope(reader, first: 1),
            Actor = reader.GetString(4),
            Reason = reader.GetString(5),
        };
        return new GovernanceHoldRow(
            hold,
            SqliteValueCodec.FromTicks(reader.GetInt64(6)),
            reader.IsDBNull(7) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    /// <inheritdoc/>
    public async ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);

        var purged = 0;
        var runs = new HashSet<Guid>();
        var approvals = new HashSet<Guid>();
        await using (var purge = Cmd(
            $"""
            DELETE FROM backwave_agent_audit
            WHERE sequence IN (
                SELECT c.sequence FROM backwave_agent_audit c
                WHERE c.recorded_at < $cutoff
                  AND c.sequence <= COALESCE((SELECT MIN(cursor_pos) FROM backwave_agent_audit_exporters), {long.MaxValue})
                  AND NOT EXISTS ({KeptChain})
                ORDER BY c.sequence
                LIMIT $batch)
            RETURNING run_id, approval_id
            """,
            connection, transaction))
        {
            purge.Parameters.AddWithValue("$cutoff", SqliteValueCodec.ToTicks(cutoff));
            purge.Parameters.AddWithValue("$runKey", RunAttribute.RunKey);
            purge.Parameters.AddWithValue("$batch", Math.Min(maxRecords, _options.Bounds.MaxPurgeBatch));
            await using var reader = await purge.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                purged++;
                if (!reader.IsDBNull(0))
                {
                    runs.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
                }
                if (!reader.IsDBNull(1))
                {
                    approvals.Add(SqliteValueCodec.ToGuid(reader.GetString(1)));
                }
            }
        }

        if (runs.Count + approvals.Count > 0)
        {
            await using var sides = Cmd(
                """
                DELETE FROM backwave_agent_audit_approvals
                WHERE approval_id IN (SELECT value FROM json_each($approvals))
                  AND NOT EXISTS (SELECT 1 FROM backwave_agent_audit a WHERE a.approval_id = backwave_agent_audit_approvals.approval_id);
                DELETE FROM backwave_agent_audit_run_attributes
                WHERE run_id IN (SELECT value FROM json_each($runs))
                  AND NOT EXISTS (SELECT 1 FROM backwave_agent_audit a WHERE a.run_id = backwave_agent_audit_run_attributes.run_id)
                """,
                connection, transaction);
            sides.Parameters.AddWithValue("$approvals", JsonIds(approvals));
            sides.Parameters.AddWithValue("$runs", JsonIds(runs));
            await sides.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return purged;
    }

    private const string HeldAtTheCutoff =
        """
        EXISTS (
            SELECT 1 FROM backwave_agent_audit_holds h
            WHERE (h.released_at IS NULL OR h.released_at >= $cutoff)
              AND (h.hold_id = k.related_id
                   OR (h.scope_kind = 1 AND h.scope_key = k.capability)
                   OR (h.scope_kind = 0 AND EXISTS (
                       SELECT 1 FROM backwave_agent_audit_run_attributes r
                       WHERE r.run_id = k.run_id AND r.key = h.scope_key AND r.value = h.scope_value))))
        """;

    private static readonly string DecisionOfAnOpenRun =
        $"""
        (k.kind IN (1, 4) AND CASE
            WHEN EXISTS (SELECT 1 FROM backwave_agent_run_attributes x WHERE x.key = $runKey AND x.value = k.run_id)
            THEN EXISTS (
                SELECT 1 FROM backwave_agent_run_attributes x
                JOIN backwave_jobs m ON m.workflow_id = x.workflow_id
                WHERE x.key = $runKey AND x.value = k.run_id AND m.state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.Cancelled}))
            ELSE EXISTS (
                SELECT 1 FROM backwave_jobs e
                WHERE e.job_id = k.execution_id
                  AND (e.state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.Cancelled}) OR EXISTS (
                      SELECT 1 FROM backwave_jobs m WHERE m.workflow_id = e.workflow_id AND m.state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.Cancelled}))))
            END)
        """;

    private static readonly string KeptChain =
        $"""
        WITH RECURSIVE chain AS (
            SELECT c.record_id, c.related_id, c.kind, c.run_id, c.execution_id, c.capability
            UNION
            SELECT p.record_id, p.related_id, p.kind, p.run_id, p.execution_id, p.capability
            FROM chain JOIN backwave_agent_audit p ON p.record_id = chain.related_id
        )
        SELECT 1 FROM chain k
        WHERE {HeldAtTheCutoff}
           OR {DecisionOfAnOpenRun}
        """;

    /// <inheritdoc/>
    public async ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(
        GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireExporterId(request.ExporterId);
        ArgumentException.ThrowIfNullOrEmpty(request.WorkerId, nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.Lease, TimeSpan.Zero, nameof(request));
        var batch = ClampPage(request.MaxRecords, nameof(request));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);

        var exporter = await ReadExporterAsync(connection, transaction, request.ExporterId, cancellationToken).ConfigureAwait(false);
        if (!GovernanceExportLease.MayClaim(exporter, request.WorkerId, request.Now))
        {
            return new GovernanceExportClaim(false, exporter!.Cursor, []);
        }
        var cursor = exporter?.Cursor ?? 0;
        await using (var take = Cmd(
            """
            INSERT INTO backwave_agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry)
            VALUES ($exporterId, 0, $workerId, $expiry)
            ON CONFLICT (exporter_id) DO UPDATE SET lease_owner = excluded.lease_owner, lease_expiry = excluded.lease_expiry
            """,
            connection, transaction))
        {
            take.Parameters.AddWithValue("$exporterId", request.ExporterId);
            take.Parameters.AddWithValue("$workerId", request.WorkerId);
            take.Parameters.AddWithValue("$expiry", SqliteValueCodec.ToTicks(request.Now + request.Lease));
            await take.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<GovernanceRecordRow> records;
        await using (var scan = Cmd(
            $"""
            SELECT {RecordColumns} FROM backwave_agent_audit a
            WHERE a.sequence > $cursor
            ORDER BY a.sequence
            LIMIT $limit
            """,
            connection, transaction))
        {
            scan.Parameters.AddWithValue("$cursor", cursor);
            scan.Parameters.AddWithValue("$limit", batch);
            records = await ReadAllAsync(scan, ReadRecordRow, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new GovernanceExportClaim(true, cursor, records);
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
        string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        ArgumentException.ThrowIfNullOrEmpty(workerId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        var exporter = await ReadExporterAsync(connection, transaction, exporterId, cancellationToken).ConfigureAwait(false);
        var result = GovernanceExportLease.Report(exporter, workerId, now);
        if (result == GovernanceExportReportResult.Applied && exportedThrough > exporter!.Cursor)
        {
            await using var move = Cmd(
                "UPDATE backwave_agent_audit_exporters SET cursor_pos = $cursor WHERE exporter_id = $exporterId", connection, transaction);
            move.Parameters.AddWithValue("$exporterId", exporterId);
            move.Parameters.AddWithValue("$cursor", exportedThrough);
            await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd($"SELECT {ExporterColumns} FROM backwave_agent_audit_exporters ORDER BY exporter_id", connection);
        return await ReadAllAsync(command, ReadExporter, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        await using var command = Cmd("DELETE FROM backwave_agent_audit_exporters WHERE exporter_id = $exporterId", connection, transaction);
        command.Parameters.AddWithValue("$exporterId", exporterId);
        var removed = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    private async ValueTask<GovernanceExporterRow?> ReadExporterAsync(
        SqliteConnection connection, SqliteTransaction transaction, string exporterId, CancellationToken cancellationToken)
    {
        await using var read = Cmd(
            $"SELECT {ExporterColumns} FROM backwave_agent_audit_exporters WHERE exporter_id = $exporterId", connection, transaction);
        read.Parameters.AddWithValue("$exporterId", exporterId);
        await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadExporter(reader) : null;
    }

    private static GovernanceExporterRow ReadExporter(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), SqliteValueCodec.FromTicks(reader.GetInt64(3)));

    private static GovernanceRecordRow ReadRecordRow(SqliteDataReader reader)
    {
        Guid? Id(int ordinal) => reader.IsDBNull(ordinal) ? null : SqliteValueCodec.ToGuid(reader.GetString(ordinal));
        int? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        var attributes = JsonSerializer.Deserialize<string[][]>(reader.GetString(27))!;
        var record = new GovernanceRecord
        {
            RecordId = SqliteValueCodec.ToGuid(reader.GetString(2)),
            Kind = SqliteValueCodec.ToEnum<GovernanceRecordKind>(reader.GetInt64(3)),
            RunId = Id(4),
            SegmentId = Id(5),
            ExecutionId = Id(6),
            Attempt = Number(7),
            ActionId = Id(8),
            RelatedId = Id(9),
            ActorKind = reader.IsDBNull(10) ? null : SqliteValueCodec.ToEnum<GovernanceActorKind>(reader.GetInt64(10)),
            Actor = Text(11),
            Subject = Text(12),
            Agent = Text(13),
            DefinitionVersion = Number(14),
            Deployment = Text(15),
            Capability = Text(16),
            Effect = Text(17),
            Resource = Text(18),
            PolicyVersion = Text(19),
            Decision = reader.IsDBNull(20) ? null : SqliteValueCodec.ToEnum<GovernanceDecision>(reader.GetInt64(20)),
            Outcome = Text(21),
            ReasonCode = Text(22),
            ActionHash = Text(23),
            ApprovalId = Id(24),
            ControlEpoch = reader.IsDBNull(25) ? null : reader.GetInt64(25),
            Detail = reader.IsDBNull(26) ? null : reader.GetFieldValue<byte[]>(26),
            RunAttributes = [.. attributes.Select(a => new RunAttribute(a[0], a[1]))],
        };
        return new GovernanceRecordRow(reader.GetInt64(0), SqliteValueCodec.FromTicks(reader.GetInt64(1)), record);
    }

    private static (int Kind, string Key, string? Value) HoldScopeColumns(GovernanceHoldScope scope) => scope switch
    {
        GovernanceHoldScope.Runs runs => (0, runs.Attribute.Key, runs.Attribute.Value),
        GovernanceHoldScope.Capability capability => (1, capability.Name, null),
        _ => throw new ArgumentException($"The store does not know the hold scope {scope.GetType().Name}.", nameof(scope)),
    };

    private static GovernanceHoldScope ReadHoldScope(SqliteDataReader reader, int first)
        => reader.GetInt32(first) == 0
            ? new GovernanceHoldScope.Runs(new RunAttribute(reader.GetString(first + 1), reader.GetString(first + 2)))
            : new GovernanceHoldScope.Capability(reader.GetString(first + 1));

    private void RequireExporterId(string exporterId)
    {
        ArgumentException.ThrowIfNullOrEmpty(exporterId);
        if (exporterId.Length > _options.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The exporter id is {exporterId.Length} characters, more than the MaxGovernanceTextLength bound of {_options.Bounds.MaxGovernanceTextLength}.",
                nameof(exporterId));
        }
    }

    private void RequireWritable(GovernanceRecord record)
    {
        var bounds = _options.Bounds;
        if (record.Detail is { Length: var length } && length > bounds.MaxGovernanceDetailBytes)
        {
            throw new ArgumentException(
                $"The detail of governance record {record.RecordId} is {length} bytes, more than the MaxGovernanceDetailBytes bound of {bounds.MaxGovernanceDetailBytes}.",
                nameof(record));
        }
        if (new[] { record.Actor, record.Subject, record.Agent, record.Deployment, record.Capability, record.Effect, record.Resource,
                record.PolicyVersion, record.Outcome, record.ReasonCode, record.ActionHash }.FirstOrDefault(t => t?.Length > bounds.MaxGovernanceTextLength) is { } text)
        {
            throw new ArgumentException(
                $"Governance record {record.RecordId} has a text field of {text.Length} characters, more than the MaxGovernanceTextLength bound of {bounds.MaxGovernanceTextLength}.",
                nameof(record));
        }
        if (record.RunAttributes.Count > 0 && record.RunId is null)
        {
            throw new ArgumentException($"Governance record {record.RecordId} has run attributes but names no run.", nameof(record));
        }
        if (record.RunAttributes.Any(a => a is null))
        {
            throw new ArgumentException($"Governance record {record.RecordId} has a null run attribute.", nameof(record));
        }
    }

    private void RequireWritable(GovernanceHold hold)
    {
        ArgumentNullException.ThrowIfNull(hold);
        var bounds = _options.Bounds;
        RequireActor(hold.Actor, $"hold {hold.HoldId}");
        if (hold.Scope is not (GovernanceHoldScope.Runs or GovernanceHoldScope.Capability))
        {
            throw new ArgumentException($"Hold {hold.HoldId} has a scope the store does not know: {hold.Scope?.GetType().Name ?? "null"}.", nameof(hold));
        }
        if (hold.Scope is GovernanceHoldScope.Capability { Name.Length: var length } && length > bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The capability of hold {hold.HoldId} is {length} characters, more than the MaxGovernanceTextLength bound of {bounds.MaxGovernanceTextLength}.",
                nameof(hold));
        }
        ArgumentNullException.ThrowIfNull(hold.Reason, nameof(hold));
        if (Encoding.UTF8.GetByteCount(hold.Reason) is var bytes && bytes > bounds.MaxGovernanceDetailBytes)
        {
            throw new ArgumentException(
                $"The reason of hold {hold.HoldId} is {bytes} bytes, more than the MaxGovernanceDetailBytes bound of {bounds.MaxGovernanceDetailBytes}.",
                nameof(hold));
        }
    }

    private void RequireActor(string actor, string what)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        if (actor.Length > _options.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The actor of {what} is {actor.Length} characters, more than the MaxGovernanceTextLength bound of {_options.Bounds.MaxGovernanceTextLength}.",
                nameof(actor));
        }
    }
}
