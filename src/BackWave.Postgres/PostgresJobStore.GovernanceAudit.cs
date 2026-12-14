using System.Data.Common;
using System.Text;
using BackWave.Storage;
using Npgsql;
using NpgsqlTypes;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IGovernanceAuditStore
{
    private const string RecordColumns =
        "a.sequence, a.recorded_at, a.record_id, a.kind, a.run_id, a.segment_id, a.execution_id, a.attempt, a.action_id, "
        + "a.related_id, a.actor_kind, a.actor, a.subject, a.agent, a.definition_version, a.deployment, a.capability, a.effect, "
        + "a.resource, a.policy_version, a.decision, a.outcome, a.reason_code, a.action_hash, a.approval_id, a.control_epoch, "
        + "a.detail, "
        + "(SELECT array_agg(r.key ORDER BY r.key, r.value) FROM backwave.agent_audit_run_attributes r WHERE r.run_id = a.run_id), "
        + "(SELECT array_agg(r.value ORDER BY r.key, r.value) FROM backwave.agent_audit_run_attributes r WHERE r.run_id = a.run_id)";

    private const string GovernanceHoldColumns =
        "h.hold_id, h.scope_kind, h.scope_key, h.scope_value, h.actor, h.reason, h.placed_at, h.released_at, h.released_by";

    private const string ExporterColumns = "exporter_id, cursor_pos, lease_owner, lease_expiry";

    private static readonly CommitHorizonLog AuditHorizon = new(
        "agent_audit_horizon", "SELECT COALESCE(MAX(sequence), 0) FROM backwave.agent_audit", "agent_audit_epoch_free");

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
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            // A refused decision may have locked an approval row or registered on the audit horizon, so a
            // savepoint takes the caller's transaction back to where the decision began.
            await callerTransaction.SaveAsync("governance_decision", cancellationToken).ConfigureAwait(false);
            var enlisted = await RecordDecisionCoreAsync(callerConnection, callerTransaction, decision, now, cancellationToken)
                .ConfigureAwait(false);
            if (enlisted == GovernanceWriteResult.Recorded)
            {
                await callerTransaction.ReleaseAsync("governance_decision", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await callerTransaction.RollbackAsync("governance_decision", cancellationToken).ConfigureAwait(false);
            }
            return enlisted;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await RecordDecisionCoreAsync(connection, ownTransaction, decision, now, cancellationToken).ConfigureAwait(false);
        if (result == GovernanceWriteResult.Recorded)
        {
            await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // The epoch row is held FOR SHARE before the statement that checks it, and the job row inside it, so no
    // apply or lift and no lease change commits between the checks and the commit: an apply's UPDATE of the
    // epoch row and every write of a job row wait for this transaction. Every control write takes the epoch
    // row before a job row, as this does.
    private async ValueTask<GovernanceWriteResult> RecordDecisionCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            SELECT 1 FROM backwave.agent_control_epoch FOR SHARE;
            WITH slot AS (
                SELECT 1 FROM backwave.jobs
                WHERE job_id = @executionId AND state = 2 AND attempt = @attempt AND lease_expiry > @leaseNow
                FOR SHARE
            ),
            facts AS (
                SELECT EXISTS (SELECT 1 FROM slot) AS live,
                       EXISTS (SELECT 1 FROM backwave.agent_audit WHERE record_id = @recordId) AS recorded,
                       (SELECT epoch FROM backwave.agent_control_epoch) <> @controlEpoch AS epoch_moved
            ),
            approval AS (
                INSERT INTO backwave.agent_audit_approvals AS p (approval_id, action_id)
                SELECT @approvalId::uuid, @actionId::uuid FROM facts
                WHERE @approvalId::uuid IS NOT NULL AND live AND NOT recorded AND NOT epoch_moved
                ON CONFLICT (approval_id) DO UPDATE SET action_id = p.action_id
                RETURNING action_id
            ),
            {InsertRecordsCtes(
                "(SELECT live AND NOT recorded AND NOT epoch_moved FROM facts) "
                + "AND NOT EXISTS (SELECT 1 FROM approval WHERE action_id IS DISTINCT FROM @actionId::uuid)")}
            SELECT f.live, f.recorded, f.epoch_moved,
                   EXISTS (SELECT 1 FROM approval WHERE action_id IS DISTINCT FROM @actionId::uuid),
                   EXISTS (SELECT 1 FROM inserted)
            FROM facts f
            """,
            connection, transaction);
        AddRecordParameters(command, [decision], now);
        command.Parameters.AddWithValue("executionId", decision.ExecutionId!.Value);
        command.Parameters.AddWithValue("attempt", decision.Attempt!.Value);
        command.Parameters.AddWithValue("leaseNow", now.ToUniversalTime());
        command.Parameters.AddWithValue("recordId", decision.RecordId);
        command.Parameters.AddWithValue("controlEpoch", decision.ControlEpoch!.Value);
        command.Parameters.AddWithValue("approvalId", (object?)decision.ApprovalId ?? DBNull.Value);
        command.Parameters.AddWithValue("actionId", (object?)decision.ActionId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return Decided(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4));
    }

    // The first result that applies, in the order the contract checks them. A record id that a concurrent write
    // took after the checks read the trail is a repeat too.
    private static GovernanceWriteResult Decided(bool live, bool recorded, bool epochMoved, bool approvalUsed, bool inserted)
        => !live ? GovernanceWriteResult.AttemptNotLive
            : recorded ? GovernanceWriteResult.AlreadyRecorded
            : epochMoved ? GovernanceWriteResult.EpochMoved
            : approvalUsed ? GovernanceWriteResult.ApprovalUsed
            : inserted ? GovernanceWriteResult.Recorded
            : GovernanceWriteResult.AlreadyRecorded;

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
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        HashSet<Guid> inserted;
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            inserted = await InsertGovernanceRecordsAsync(callerConnection, callerTransaction, distinct, now, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            inserted = await InsertGovernanceRecordsAsync(connection, transaction: null, distinct, now, cancellationToken)
                .ConfigureAwait(false);
        }
        var seen = new HashSet<Guid>();
        return
        [
            .. records.Select(r => seen.Add(r.RecordId) && inserted.Contains(r.RecordId)
                ? GovernanceWriteResult.Recorded
                : GovernanceWriteResult.AlreadyRecorded),
        ];
    }

    // One statement, so the records and their run attributes are written together or not at all.
    private async ValueTask<HashSet<Guid>> InsertGovernanceRecordsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<GovernanceRecord> records, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var inserted = new HashSet<Guid>();
        if (records.Count == 0)
        {
            return inserted;
        }
        await using var command = Cmd($"WITH {InsertRecordsCtes("true")} SELECT record_id FROM inserted", connection, transaction);
        AddRecordParameters(command, records, now);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            inserted.Add(reader.GetGuid(0));
        }
        return inserted;
    }

    // Inserts the records that pass the gate, in list order, and adds the run attributes of each one written.
    // The attribute upsert locks a row that exists already, in the order the purge locks them, so a purge that
    // would delete it waits for this write and then sees its record.
    private static string InsertRecordsCtes(string gate) =>
        $"""
        inserted AS (
            INSERT INTO backwave.agent_audit
                (record_id, kind, recorded_at, run_id, segment_id, execution_id, attempt, action_id, related_id, actor_kind,
                 actor, subject, agent, definition_version, deployment, capability, effect, resource, policy_version,
                 decision, outcome, reason_code, action_hash, approval_id, control_epoch, detail)
            SELECT r.record_id, r.kind, @now, r.run_id, r.segment_id, r.execution_id, r.attempt, r.action_id, r.related_id,
                   r.actor_kind, r.actor, r.subject, r.agent, r.definition_version, r.deployment, r.capability, r.effect,
                   r.resource, r.policy_version, r.decision, r.outcome, r.reason_code, r.action_hash, r.approval_id,
                   r.control_epoch, r.detail
            FROM unnest(
                @recordIds::uuid[], @kinds::int[], @runIds::uuid[], @segmentIds::uuid[], @executionIds::uuid[],
                @attempts::int[], @actionIds::uuid[], @relatedIds::uuid[], @actorKinds::int[], @actors::text[],
                @subjects::text[], @agents::text[], @definitionVersions::int[], @deployments::text[], @capabilities::text[],
                @effects::text[], @resources::text[], @policyVersions::text[], @decisions::int[], @outcomes::text[],
                @reasonCodes::text[], @actionHashes::text[], @approvalIds::uuid[], @controlEpochs::bigint[], @details::bytea[])
                WITH ORDINALITY AS r(
                    record_id, kind, run_id, segment_id, execution_id, attempt, action_id, related_id, actor_kind, actor,
                    subject, agent, definition_version, deployment, capability, effect, resource, policy_version, decision,
                    outcome, reason_code, action_hash, approval_id, control_epoch, detail, ord)
            WHERE {gate}
            ORDER BY r.ord
            ON CONFLICT (record_id) DO NOTHING
            RETURNING record_id, run_id
        ),
        attributes AS (
            INSERT INTO backwave.agent_audit_run_attributes AS t (run_id, key, value)
            SELECT DISTINCT i.run_id, x.key, x.value
            FROM inserted i
            JOIN unnest(@attributeRecordIds::uuid[], @attributeKeys::text[], @attributeValues::text[]) AS x(record_id, key, value)
                ON x.record_id = i.record_id
            ORDER BY i.run_id, x.key, x.value
            ON CONFLICT (run_id, key, value) DO UPDATE SET key = t.key WHERE false
        )
        """;

    private static void AddRecordParameters(NpgsqlCommand command, IReadOnlyList<GovernanceRecord> records, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("recordIds", records.Select(r => r.RecordId).ToArray());
        command.Parameters.AddWithValue("kinds", records.Select(r => (int)r.Kind).ToArray());
        command.Parameters.AddWithValue("runIds", records.Select(r => r.RunId).ToArray());
        command.Parameters.AddWithValue("segmentIds", records.Select(r => r.SegmentId).ToArray());
        command.Parameters.AddWithValue("executionIds", records.Select(r => r.ExecutionId).ToArray());
        command.Parameters.AddWithValue("attempts", records.Select(r => r.Attempt).ToArray());
        command.Parameters.AddWithValue("actionIds", records.Select(r => r.ActionId).ToArray());
        command.Parameters.AddWithValue("relatedIds", records.Select(r => r.RelatedId).ToArray());
        command.Parameters.AddWithValue("actorKinds", records.Select(r => (int?)r.ActorKind).ToArray());
        command.Parameters.AddWithValue("actors", records.Select(r => r.Actor).ToArray());
        command.Parameters.AddWithValue("subjects", records.Select(r => r.Subject).ToArray());
        command.Parameters.AddWithValue("agents", records.Select(r => r.Agent).ToArray());
        command.Parameters.AddWithValue("definitionVersions", records.Select(r => r.DefinitionVersion).ToArray());
        command.Parameters.AddWithValue("deployments", records.Select(r => r.Deployment).ToArray());
        command.Parameters.AddWithValue("capabilities", records.Select(r => r.Capability).ToArray());
        command.Parameters.AddWithValue("effects", records.Select(r => r.Effect).ToArray());
        command.Parameters.AddWithValue("resources", records.Select(r => r.Resource).ToArray());
        command.Parameters.AddWithValue("policyVersions", records.Select(r => r.PolicyVersion).ToArray());
        command.Parameters.AddWithValue("decisions", records.Select(r => (int?)r.Decision).ToArray());
        command.Parameters.AddWithValue("outcomes", records.Select(r => r.Outcome).ToArray());
        command.Parameters.AddWithValue("reasonCodes", records.Select(r => r.ReasonCode).ToArray());
        command.Parameters.AddWithValue("actionHashes", records.Select(r => r.ActionHash).ToArray());
        command.Parameters.AddWithValue("approvalIds", records.Select(r => r.ApprovalId).ToArray());
        command.Parameters.AddWithValue("controlEpochs", records.Select(r => r.ControlEpoch).ToArray());
        command.Parameters.Add(new NpgsqlParameter("details", NpgsqlDbType.Array | NpgsqlDbType.Bytea)
        {
            Value = records.Select(r => r.Detail).ToArray(),
        });
        var attributes = records.SelectMany(r => r.RunAttributes.Select(a => (r.RecordId, a))).ToArray();
        command.Parameters.AddWithValue("attributeRecordIds", attributes.Select(x => x.RecordId).ToArray());
        command.Parameters.AddWithValue("attributeKeys", attributes.Select(x => x.a.Key).ToArray());
        command.Parameters.AddWithValue("attributeValues", attributes.Select(x => x.a.Value).ToArray());
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        GovernanceRecordQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampPage(query.Limit, nameof(query));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {RecordColumns} FROM backwave.agent_audit a
            WHERE a.sequence > @after
              AND (@recordId::uuid IS NULL OR a.record_id = @recordId::uuid)
              AND (@runId::uuid IS NULL OR a.run_id = @runId::uuid)
              AND (@executionId::uuid IS NULL OR a.execution_id = @executionId::uuid)
              AND (@actionId::uuid IS NULL OR a.action_id = @actionId::uuid)
              AND (@kind::int IS NULL OR a.kind = @kind::int)
              AND (cardinality(@keys::text[]) = 0 OR (a.run_id IS NOT NULL AND NOT EXISTS (
                  SELECT 1 FROM unnest(@keys::text[], @values::text[]) AS q(key, value)
                  WHERE NOT EXISTS (
                      SELECT 1 FROM backwave.agent_audit_run_attributes r
                      WHERE r.run_id = a.run_id AND r.key = q.key AND r.value = q.value))))
            ORDER BY a.sequence
            LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("after", query.After);
        command.Parameters.AddWithValue("recordId", (object?)query.RecordId ?? DBNull.Value);
        command.Parameters.AddWithValue("runId", (object?)query.RunId ?? DBNull.Value);
        command.Parameters.AddWithValue("executionId", (object?)query.ExecutionId ?? DBNull.Value);
        command.Parameters.AddWithValue("actionId", (object?)query.ActionId ?? DBNull.Value);
        command.Parameters.AddWithValue("kind", (object?)(int?)query.Kind ?? DBNull.Value);
        command.Parameters.AddWithValue("keys", query.Attributes.Select(a => a.Key).ToArray());
        command.Parameters.AddWithValue("values", query.Attributes.Select(a => a.Value).ToArray());
        command.Parameters.AddWithValue("limit", limit);
        return await ReadRecordRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
        Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
    {
        var page = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {RecordColumns} FROM backwave.agent_audit a
            WHERE a.sequence > @after AND a.kind = 1 AND a.decision = 0
              AND (@executionId::uuid IS NULL OR a.execution_id = @executionId::uuid)
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit o WHERE o.related_id = a.record_id AND o.kind IN (2, 3))
            ORDER BY a.sequence
            LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("after", after);
        command.Parameters.AddWithValue("executionId", (object?)executionId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", page);
        return await ReadRecordRowsAsync(command, cancellationToken).ConfigureAwait(false);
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await PlaceHoldCoreAsync(connection, transaction: null, hold, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceHoldPlaceResult> PlaceHoldCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await TryPlaceHoldAsync(connection, transaction, hold, now, cancellationToken).ConfigureAwait(false))
        {
            return GovernanceHoldPlaceResult.Placed;
        }
        var existing = await ReadHoldAsync(connection, transaction, hold.HoldId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Hold {hold.HoldId} conflicted on insert but has no row.");
        return existing.Hold == hold ? GovernanceHoldPlaceResult.AlreadyPresent : GovernanceHoldPlaceResult.Conflict;
    }

    private async ValueTask<bool> TryPlaceHoldAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(
            """
            INSERT INTO backwave.agent_audit_holds (hold_id, scope_kind, scope_key, scope_value, actor, reason, placed_at)
            VALUES (@holdId, @scopeKind, @scopeKey, @scopeValue, @actor, @reason, @placedAt)
            ON CONFLICT (hold_id) DO NOTHING
            """,
            connection, transaction);
        var (kind, key, value) = HoldScopeColumns(hold.Scope);
        insert.Parameters.AddWithValue("holdId", hold.HoldId);
        insert.Parameters.AddWithValue("scopeKind", kind);
        insert.Parameters.AddWithValue("scopeKey", key);
        insert.Parameters.AddWithValue("scopeValue", (object?)value ?? DBNull.Value);
        insert.Parameters.AddWithValue("actor", hold.Actor);
        insert.Parameters.AddWithValue("reason", hold.Reason);
        insert.Parameters.AddWithValue("placedAt", now.UtcTicks);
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReleaseHoldAsync(connection, transaction: null, holdId, actor, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceHoldReleaseResult> ReleaseHoldAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid holdId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var release = Cmd(
            """
            WITH released AS (
                UPDATE backwave.agent_audit_holds SET released_at = @now, released_by = @actor
                WHERE hold_id = @holdId AND released_at IS NULL
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM released), (SELECT count(*) FROM backwave.agent_audit_holds WHERE hold_id = @holdId)
            """,
            connection, transaction);
        release.Parameters.AddWithValue("holdId", holdId);
        release.Parameters.AddWithValue("actor", actor);
        release.Parameters.AddWithValue("now", now.UtcTicks);
        await using var reader = await release.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1)) switch
        {
            (1, _) => GovernanceHoldReleaseResult.Released,
            (_, 1) => GovernanceHoldReleaseResult.AlreadyReleased,
            _ => GovernanceHoldReleaseResult.NotFound,
        };
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHoldAsync(connection, transaction: null, holdId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceHoldRow?> ReadHoldAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid holdId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {GovernanceHoldColumns} FROM backwave.agent_audit_holds h WHERE h.hold_id = @holdId", connection, transaction);
        command.Parameters.AddWithValue("holdId", holdId);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var hold = new GovernanceHold
        {
            HoldId = reader.GetGuid(0),
            Scope = ReadHoldScope(reader, first: 1),
            Actor = reader.GetString(4),
            Reason = reader.GetString(5),
        };
        return new GovernanceHoldRow(
            hold,
            Instant(reader.GetInt64(6)),
            reader.IsDBNull(7) ? null : Instant(reader.GetInt64(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    /// <inheritdoc/>
    public async ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var window = new List<long>();
        var runs = new HashSet<Guid>();
        var approvals = new HashSet<Guid>();
        await using (var take = Cmd(
            $"""
            SELECT c.sequence, c.run_id, c.approval_id FROM backwave.agent_audit c
            WHERE c.recorded_at < @cutoff
              AND c.sequence <= COALESCE((SELECT MIN(cursor_pos) FROM backwave.agent_audit_exporters), {long.MaxValue})
              AND NOT EXISTS ({KeptChain})
            ORDER BY c.sequence
            LIMIT @batch
            FOR UPDATE OF c SKIP LOCKED
            """,
            connection, transaction))
        {
            take.Parameters.AddWithValue("cutoff", cutoff.UtcTicks);
            take.Parameters.AddWithValue("runKey", RunAttribute.RunKey);
            take.Parameters.AddWithValue("batch", Math.Min(maxRecords, _options.Bounds.MaxPurgeBatch));
            await using var reader = await take.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                window.Add(reader.GetInt64(0));
                if (!reader.IsDBNull(1))
                {
                    runs.Add(reader.GetGuid(1));
                }
                if (!reader.IsDBNull(2))
                {
                    approvals.Add(reader.GetGuid(2));
                }
            }
        }
        if (window.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // The side rows are locked in the order every writer takes them, approvals and then run attributes, so
        // the deletes below see a record that a writer holding one of them committed. Then the workflow rows of
        // each decision on a candidate's chain are locked as the sweep locks them: an append holds FOR SHARE on
        // its workflow row until it commits, so a candidate whose run an append is filling stays this time,
        // and a later append waits for this purge. Nothing waits while it holds a workflow row.
        var fenced = new List<long>();
        await using (var fence = Cmd(
            """
            SELECT 1 FROM backwave.agent_audit_approvals WHERE approval_id = ANY(@approvals) ORDER BY approval_id FOR UPDATE;
            SELECT 1 FROM backwave.agent_audit_run_attributes WHERE run_id = ANY(@runs) ORDER BY run_id, key, value FOR UPDATE;
            WITH RECURSIVE chain AS (
                SELECT c.sequence AS root, c.related_id, c.kind, c.run_id, c.execution_id
                FROM backwave.agent_audit c WHERE c.sequence = ANY(@window)
                UNION
                SELECT chain.root, p.related_id, p.kind, p.run_id, p.execution_id
                FROM chain JOIN backwave.agent_audit p ON p.record_id = chain.related_id
            ),
            fences AS (
                SELECT chain.root, x.workflow_id FROM chain
                JOIN backwave.agent_run_attributes x ON x.key = @runKey AND x.value = chain.run_id::text
                WHERE chain.kind IN (1, 4)
                UNION
                SELECT chain.root, e.workflow_id FROM chain
                JOIN backwave.jobs e ON e.job_id = chain.execution_id
                WHERE chain.kind IN (1, 4) AND e.workflow_id IS NOT NULL
            ),
            locked AS (
                SELECT w.workflow_id FROM backwave.workflows w
                WHERE w.workflow_id IN (SELECT workflow_id FROM fences)
                ORDER BY w.workflow_id
                FOR NO KEY UPDATE OF w SKIP LOCKED
            ),
            taken AS (SELECT COALESCE(array_agg(workflow_id), '{}') AS ids FROM locked)
            SELECT s.root FROM unnest(@window) AS s(root), taken t
            WHERE NOT EXISTS (SELECT 1 FROM fences f WHERE f.root = s.root AND f.workflow_id <> ALL (t.ids))
            """,
            connection, transaction))
        {
            fence.Parameters.AddWithValue("approvals", approvals.ToArray());
            fence.Parameters.AddWithValue("runs", runs.ToArray());
            fence.Parameters.AddWithValue("window", window.ToArray());
            fence.Parameters.AddWithValue("runKey", RunAttribute.RunKey);
            await using var reader = await fence.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                fenced.Add(reader.GetInt64(0));
            }
        }

        // Each statement reads a snapshot taken after the locks, so the keep rules see every append that
        // committed before them. The side rows go when no record is left that names them.
        var purged = 0;
        await using (var purge = Cmd(
            $"""
            DELETE FROM backwave.agent_audit c
            WHERE c.sequence = ANY(@fenced) AND NOT EXISTS ({KeptChain})
            RETURNING 1;
            DELETE FROM backwave.agent_audit_approvals p
            WHERE p.approval_id = ANY(@approvals)
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.approval_id = p.approval_id);
            DELETE FROM backwave.agent_audit_run_attributes t
            WHERE t.run_id = ANY(@runs)
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.run_id = t.run_id)
            """,
            connection, transaction))
        {
            purge.Parameters.AddWithValue("fenced", fenced.ToArray());
            purge.Parameters.AddWithValue("cutoff", cutoff.UtcTicks);
            purge.Parameters.AddWithValue("runKey", RunAttribute.RunKey);
            purge.Parameters.AddWithValue("approvals", approvals.ToArray());
            purge.Parameters.AddWithValue("runs", runs.ToArray());
            await using var reader = await purge.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                purged++;
            }
        }
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return purged;
    }

    // A candidate c is kept when a record of its relatedId chain, walked up from c itself, is kept on its own:
    // a hold that keeps at the cutoff names it by its relatedId, its capability, or its run's audit attributes,
    // or it is an effect or signal decision of an open run. That is the downward fixed point of the hold rule,
    // decided per candidate. A run is open while a member is not Succeeded (3) or Cancelled (4). Its members are
    // the jobs of the workflows its $run index rows name, or, with none, the decision's execution and the jobs
    // of that job's workflow.
    private const string KeptChain =
        """
        WITH RECURSIVE chain AS (
            SELECT c.record_id, c.related_id, c.kind, c.run_id, c.execution_id, c.capability
            UNION
            SELECT p.record_id, p.related_id, p.kind, p.run_id, p.execution_id, p.capability
            FROM chain JOIN backwave.agent_audit p ON p.record_id = chain.related_id
        )
        SELECT 1 FROM chain k
        WHERE EXISTS (
                SELECT 1 FROM backwave.agent_audit_holds h
                WHERE (h.released_at IS NULL OR h.released_at >= @cutoff)
                  AND (h.hold_id = k.related_id
                       OR (h.scope_kind = 1 AND h.scope_key = k.capability)
                       OR (h.scope_kind = 0 AND EXISTS (
                           SELECT 1 FROM backwave.agent_audit_run_attributes r
                           WHERE r.run_id = k.run_id AND r.key = h.scope_key AND r.value = h.scope_value))))
           OR (k.kind IN (1, 4) AND CASE
               WHEN EXISTS (SELECT 1 FROM backwave.agent_run_attributes x WHERE x.key = @runKey AND x.value = k.run_id::text)
               THEN EXISTS (
                   SELECT 1 FROM backwave.agent_run_attributes x
                   JOIN backwave.jobs m ON m.workflow_id = x.workflow_id
                   WHERE x.key = @runKey AND x.value = k.run_id::text AND m.state NOT IN (3, 4))
               ELSE EXISTS (
                   SELECT 1 FROM backwave.jobs e
                   WHERE e.job_id = k.execution_id
                     AND (e.state NOT IN (3, 4) OR EXISTS (
                         SELECT 1 FROM backwave.jobs m WHERE m.workflow_id = e.workflow_id AND m.state NOT IN (3, 4))))
               END)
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // The upsert registers the exporter or takes its lease, and locks the row either way, so one worker at a
        // time claims and the cursor read below is the committed one.
        long cursor;
        await using (var take = Cmd(
            """
            INSERT INTO backwave.agent_audit_exporters AS e (exporter_id, cursor_pos, lease_owner, lease_expiry)
            VALUES (@exporterId, 0, @workerId, @expiry)
            ON CONFLICT (exporter_id) DO UPDATE SET lease_owner = @workerId, lease_expiry = @expiry
                WHERE e.lease_owner = @workerId OR e.lease_expiry <= @now
            RETURNING cursor_pos
            """,
            connection, transaction))
        {
            take.Parameters.AddWithValue("exporterId", request.ExporterId);
            take.Parameters.AddWithValue("workerId", request.WorkerId);
            take.Parameters.AddWithValue("expiry", (request.Now + request.Lease).UtcTicks);
            take.Parameters.AddWithValue("now", request.Now.UtcTicks);
            if (await take.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not long taken)
            {
                await using var read = Cmd(
                    "SELECT cursor_pos FROM backwave.agent_audit_exporters WHERE exporter_id = @exporterId", connection, transaction);
                read.Parameters.AddWithValue("exporterId", request.ExporterId);
                var held = (long)(await read.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new GovernanceExportClaim(false, held, []);
            }
            cursor = taken;
        }

        IReadOnlyList<GovernanceRecordRow> records = [];
        if (await AdvanceCommitHorizonAsync(connection, transaction, AuditHorizon, cancellationToken).ConfigureAwait(false)
            is { } horizon)
        {
            await using var scan = Cmd(
                $"""
                SELECT {RecordColumns} FROM backwave.agent_audit a
                WHERE a.sequence > @cursor AND a.sequence <= @horizon
                ORDER BY a.sequence
                LIMIT @limit
                """,
                connection, transaction);
            scan.Parameters.AddWithValue("cursor", cursor);
            scan.Parameters.AddWithValue("horizon", horizon);
            scan.Parameters.AddWithValue("limit", batch);
            records = await ReadRecordRowsAsync(scan, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return new GovernanceExportClaim(true, cursor, records);
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
        string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        ArgumentException.ThrowIfNullOrEmpty(workerId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        GovernanceExporterRow? exporter = null;
        await using (var read = Cmd(
            $"SELECT {ExporterColumns} FROM backwave.agent_audit_exporters WHERE exporter_id = @exporterId FOR UPDATE",
            connection, transaction))
        {
            read.Parameters.AddWithValue("exporterId", exporterId);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                exporter = ReadExporter(reader);
            }
        }
        var result = GovernanceExportLease.Report(exporter, workerId, now);
        if (result == GovernanceExportReportResult.Applied && exportedThrough > exporter!.Cursor)
        {
            await using var move = Cmd(
                "UPDATE backwave.agent_audit_exporters SET cursor_pos = @cursor WHERE exporter_id = @exporterId", connection, transaction);
            move.Parameters.AddWithValue("exporterId", exporterId);
            move.Parameters.AddWithValue("cursor", exportedThrough);
            await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {ExporterColumns} FROM backwave.agent_audit_exporters ORDER BY exporter_id COLLATE \"C\"", connection);
        var exporters = new List<GovernanceExporterRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            exporters.Add(ReadExporter(reader));
        }
        return exporters;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd("DELETE FROM backwave.agent_audit_exporters WHERE exporter_id = @exporterId", connection);
        command.Parameters.AddWithValue("exporterId", exporterId);
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static GovernanceExporterRow ReadExporter(NpgsqlDataReader reader)
        => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), Instant(reader.GetInt64(3)));

    private static async ValueTask<IReadOnlyList<GovernanceRecordRow>> ReadRecordRowsAsync(
        NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<GovernanceRecordRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadRecordRow(reader));
        }
        return rows;
    }

    private static GovernanceRecordRow ReadRecordRow(NpgsqlDataReader reader)
    {
        Guid? Id(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);
        int? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        var keys = reader.IsDBNull(27) ? [] : reader.GetFieldValue<string[]>(27);
        var values = reader.IsDBNull(28) ? [] : reader.GetFieldValue<string[]>(28);
        var record = new GovernanceRecord
        {
            RecordId = reader.GetGuid(2),
            Kind = (GovernanceRecordKind)reader.GetInt32(3),
            RunId = Id(4),
            SegmentId = Id(5),
            ExecutionId = Id(6),
            Attempt = Number(7),
            ActionId = Id(8),
            RelatedId = Id(9),
            ActorKind = (GovernanceActorKind?)Number(10),
            Actor = Text(11),
            Subject = Text(12),
            Agent = Text(13),
            DefinitionVersion = Number(14),
            Deployment = Text(15),
            Capability = Text(16),
            Effect = Text(17),
            Resource = Text(18),
            PolicyVersion = Text(19),
            Decision = (GovernanceDecision?)Number(20),
            Outcome = Text(21),
            ReasonCode = Text(22),
            ActionHash = Text(23),
            ApprovalId = Id(24),
            ControlEpoch = reader.IsDBNull(25) ? null : reader.GetInt64(25),
            Detail = reader.IsDBNull(26) ? null : reader.GetFieldValue<byte[]>(26),
            RunAttributes = [.. keys.Zip(values, (key, value) => new RunAttribute(key, value))],
        };
        return new GovernanceRecordRow(reader.GetInt64(0), Instant(reader.GetInt64(1)), record);
    }

    private static (int Kind, string Key, string? Value) HoldScopeColumns(GovernanceHoldScope scope) => scope switch
    {
        GovernanceHoldScope.Runs runs => (0, runs.Attribute.Key, runs.Attribute.Value),
        GovernanceHoldScope.Capability capability => (1, capability.Name, null),
        _ => throw new ArgumentException($"The store does not know the hold scope {scope.GetType().Name}.", nameof(scope)),
    };

    private static GovernanceHoldScope ReadHoldScope(NpgsqlDataReader reader, int first)
        => reader.GetInt32(first) == 0
            ? new GovernanceHoldScope.Runs(new RunAttribute(reader.GetString(first + 1), reader.GetString(first + 2)))
            : new GovernanceHoldScope.Capability(reader.GetString(first + 1));

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, _options.Bounds.MaxMonitorPageSize);
    }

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
