using System.Data.Common;
using System.Text;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IGovernanceAuditStore
{
    private const string RecordColumns =
        "a.sequence, a.recorded_at, a.record_id, a.kind, a.run_id, a.segment_id, a.execution_id, a.attempt, a.action_id, "
        + "a.related_id, a.actor_kind, a.actor, a.subject, a.agent, a.definition_version, a.deployment, a.capability, a.effect, "
        + "a.resource_name, a.policy_version, a.decision, a.outcome, a.reason_code, a.action_hash, a.approval_id, a.control_epoch, "
        + "a.detail";

    private const string GovernanceHoldColumns =
        "h.hold_id, h.scope_kind, h.scope_key, h.scope_value, h.actor, h.reason, h.placed_at, h.released_at, h.released_by";

    private const string ExporterColumns = "exporter_id, cursor_pos, lease_owner, lease_expiry";

    // The governance text columns are VARCHAR2(1000 CHAR), so a wider MaxGovernanceTextLength would pass the
    // store's guard and fail the insert with ORA-12899.
    private const int GovernanceTextColumnLength = 1000;

    // The control epoch's lock for a decision, held to the commit (see RecordDecisionCoreAsync).
    private const string EpochShareLock = "LOCK TABLE backwave.agent_control_epoch IN SHARE MODE;";

    private static readonly CommitHorizonLog AuditHorizon = new(
        "agent_audit_horizon", "SELECT COALESCE(MAX(sequence), 0) FROM backwave.agent_audit", "agent_audit_epoch_free");

    // The one order every writer and the purge lock audit run attribute rows in, so no two of them wait for each
    // other in a cycle. Oracle locks the rows of one FOR UPDATE in no defined order, so each row is locked by a
    // statement of its own in this order.
    private static readonly Comparison<(Guid RunId, string Key, string Value)> AuditAttributeOrder = static (a, b)
        => a.RunId.CompareTo(b.RunId) is var byRun and not 0 ? byRun
            : string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey
            : string.CompareOrdinal(a.Value, b.Value);

    private static StoreBounds RejectGovernanceTextWiderThanColumn(StoreBounds bounds)
    {
        if (bounds.MaxGovernanceTextLength > GovernanceTextColumnLength)
        {
            throw new ArgumentException(
                $"MaxGovernanceTextLength cannot exceed {GovernanceTextColumnLength} on Oracle: the governance text columns " +
                $"are VARCHAR2({GovernanceTextColumnLength} CHAR). This bound can only be tightened on this adapter.",
                nameof(options));
        }
        return bounds;
    }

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
            // A refused decision may hold the epoch table, the job row, and an approval row, so a savepoint takes
            // the caller's transaction back to where the decision began, and releases them.
            callerTransaction.Save("governance_decision");
            var enlisted = await RecordDecisionCoreAsync(callerConnection, callerTransaction, decision, now, cancellationToken)
                .ConfigureAwait(false);
            if (enlisted != GovernanceWriteResult.Recorded)
            {
                callerTransaction.Rollback("governance_decision");
            }
            return enlisted;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await RecordDecisionCoreAsync(connection, ownTransaction, decision, now, cancellationToken).ConfigureAwait(false);
        if (result == GovernanceWriteResult.Recorded)
        {
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // Every lock here is held to the commit. Oracle has no shared row lock, so the epoch table's SHARE lock stands
    // in for FOR SHARE of its row: decisions share it, the UPDATE of an apply or a lift waits for every open
    // decision, and a decision waits for an apply or a lift in flight and then reads the epoch it moved to.
    private async ValueTask<GovernanceWriteResult> RecordDecisionCoreAsync(
        OracleConnection connection, OracleTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var live = await LockLiveAttemptAsync(
            connection, transaction, EpochShareLock, [], decision.ExecutionId!.Value, decision.Attempt!.Value, now, cancellationToken)
            .ConfigureAwait(false);
        return live
            ? await DecideUnderLocksAsync(connection, transaction, decision, now, cancellationToken).ConfigureAwait(false)
            : GovernanceWriteResult.AttemptNotLive;
    }

    // Runs `locksFirst`, PL/SQL that takes the locks the caller's order puts before the job row, and then locks the
    // job row FOR UPDATE with the live predicates at the locking level, so a lease change that commits while this
    // waits makes Oracle re-read the row and find the attempt not live, and none commits after the check. Both hold
    // to the commit. Returns whether the attempt is live.
    private async ValueTask<bool> LockLiveAttemptAsync(
        OracleConnection connection, OracleTransaction transaction, string locksFirst, OracleParameter[] parameters, Guid jobId,
        int attempt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var live = OutLong("live");
        await using var command = Cmd(
            $"""
            DECLARE
                present NUMBER;
            BEGIN
                {locksFirst}
                BEGIN
                    SELECT 1 INTO present FROM backwave.jobs
                    WHERE job_id = :jobId AND state = 2 AND attempt = :attempt AND lease_expiry > :leaseNow
                    FOR UPDATE;
                    :live := 1;
                EXCEPTION
                    WHEN NO_DATA_FOUND THEN
                        :live := 0;
                END;
            END;
            """,
            connection, transaction);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add(Raw("jobId", jobId));
        command.Parameters.Add(Int("attempt", attempt));
        command.Parameters.Add(Tstz("leaseNow", now));
        command.Parameters.Add(live);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return ((OracleDecimal)live.Value).ToInt64() == 1;
    }

    // The rest of a decision, under the epoch table's SHARE lock and the job row of its live attempt. The approval
    // row is inserted, or locked when another decision has it, so of two transactions that name one approval for
    // two actions only one can commit.
    private async ValueTask<GovernanceWriteResult> DecideUnderLocksAsync(
        OracleConnection connection, OracleTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var recorded = OutLong("recorded");
        var epochMoved = OutLong("epochMoved");
        var approvalUsed = OutLong("approvalUsed");
        await using (var facts = Cmd(
            """
            DECLARE
                is_stored     NUMBER;
                current_epoch NUMBER;
                held          RAW(16);
            BEGIN
                SELECT COUNT(*) INTO is_stored FROM backwave.agent_audit WHERE record_id = :recordId;
                SELECT epoch INTO current_epoch FROM backwave.agent_control_epoch WHERE id = 1;
                :recorded := is_stored;
                :epochMoved := CASE WHEN current_epoch = :controlEpoch THEN 0 ELSE 1 END;
                :approvalUsed := 0;
                IF :approvalId IS NOT NULL AND is_stored = 0 AND current_epoch = :controlEpoch THEN
                    LOOP
                        BEGIN
                            SELECT action_id INTO held FROM backwave.agent_audit_approvals
                            WHERE approval_id = :approvalId
                            FOR UPDATE;
                            EXIT;
                        EXCEPTION
                            WHEN NO_DATA_FOUND THEN
                                BEGIN
                                    INSERT INTO backwave.agent_audit_approvals (approval_id, action_id)
                                    VALUES (:approvalId, :actionId);
                                    held := :actionId;
                                    EXIT;
                                EXCEPTION
                                    WHEN DUP_VAL_ON_INDEX THEN
                                        NULL;
                                END;
                        END;
                    END LOOP;
                    IF NOT ((held IS NULL AND :actionId IS NULL) OR (held IS NOT NULL AND :actionId IS NOT NULL AND held = :actionId)) THEN
                        :approvalUsed := 1;
                    END IF;
                END IF;
            END;
            """,
            connection, transaction))
        {
            facts.Parameters.Add(Raw("recordId", decision.RecordId));
            facts.Parameters.Add(Long("controlEpoch", decision.ControlEpoch!.Value));
            facts.Parameters.Add(RawN("approvalId", decision.ApprovalId));
            facts.Parameters.Add(RawN("actionId", decision.ActionId));
            facts.Parameters.AddRange(new[] { recorded, epochMoved, approvalUsed });
            await facts.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        var (isRecorded, moved, used) = (Flag(recorded), Flag(epochMoved), Flag(approvalUsed));
        if (Decided(isRecorded, moved, used, inserted: true) is var refused and not GovernanceWriteResult.Recorded)
        {
            return refused;
        }
        var inserted = await InsertGovernanceRecordsAsync(connection, transaction, [decision], now, cancellationToken).ConfigureAwait(false);
        return Decided(isRecorded, moved, used, inserted.Count == 1);

        static bool Flag(OracleParameter parameter) => ((OracleDecimal)parameter.Value).ToInt64() > 0;
    }

    // The first result that applies to a live attempt, in the order the contract checks them. A record id that a
    // concurrent write took after the checks read the trail is a repeat too.
    private static GovernanceWriteResult Decided(bool recorded, bool epochMoved, bool approvalUsed, bool inserted)
        => recorded ? GovernanceWriteResult.AlreadyRecorded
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
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
            inserted = await InsertGovernanceRecordsAsync(connection, ownTransaction, distinct, now, cancellationToken)
                .ConfigureAwait(false);
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        var seen = new HashSet<Guid>();
        return
        [
            .. records.Select(r => seen.Add(r.RecordId) && inserted.Contains(r.RecordId)
                ? GovernanceWriteResult.Recorded
                : GovernanceWriteResult.AlreadyRecorded),
        ];
    }

    // Inserts the records in list order, and then adds the run attributes of each one written. A record id that
    // is taken fails its insert alone, and the transaction goes on. The records come first, so a repeat adds no
    // attribute row, and the attribute rows come after every record in one sorted pass, as the purge locks them.
    private async ValueTask<HashSet<Guid>> InsertGovernanceRecordsAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyList<GovernanceRecord> records, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var inserted = new HashSet<Guid>();
        var written = new List<GovernanceRecord>();
        foreach (var record in records)
        {
            if (await TryInsertRecordAsync(connection, transaction, record, now, cancellationToken).ConfigureAwait(false))
            {
                inserted.Add(record.RecordId);
                written.Add(record);
            }
        }
        await AddAuditRunAttributesAsync(connection, transaction, written, cancellationToken).ConfigureAwait(false);
        return inserted;
    }

    // The statement trigger on agent_audit registers the transaction on the audit commit horizon before the row
    // draws its sequence, and the registration holds to the commit.
    private async ValueTask<bool> TryInsertRecordAsync(
        OracleConnection connection, OracleTransaction transaction, GovernanceRecord record, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(
            """
            INSERT INTO backwave.agent_audit
                (record_id, kind, recorded_at, run_id, segment_id, execution_id, attempt, action_id, related_id, actor_kind,
                 actor, subject, agent, definition_version, deployment, capability, effect, resource_name, policy_version,
                 decision, outcome, reason_code, action_hash, approval_id, control_epoch, detail)
            VALUES (:recordId, :kind, :recordedAt, :runId, :segmentId, :executionId, :attempt, :actionId, :relatedId, :actorKind,
                    :actor, :subject, :agent, :definitionVersion, :deployment, :capability, :effect, :resourceName, :policyVersion,
                    :decision, :outcome, :reasonCode, :actionHash, :approvalId, :controlEpoch, :detail)
            """,
            connection, transaction);
        insert.Parameters.Add(Raw("recordId", record.RecordId));
        insert.Parameters.Add(Int("kind", (int)record.Kind));
        insert.Parameters.Add(Long("recordedAt", now.UtcTicks));
        insert.Parameters.Add(RawN("runId", record.RunId));
        insert.Parameters.Add(RawN("segmentId", record.SegmentId));
        insert.Parameters.Add(RawN("executionId", record.ExecutionId));
        insert.Parameters.Add(IntN("attempt", record.Attempt));
        insert.Parameters.Add(RawN("actionId", record.ActionId));
        insert.Parameters.Add(RawN("relatedId", record.RelatedId));
        insert.Parameters.Add(IntN("actorKind", (int?)record.ActorKind));
        insert.Parameters.Add(StrN("actor", EncodeText(record.Actor)));
        insert.Parameters.Add(StrN("subject", EncodeText(record.Subject)));
        insert.Parameters.Add(StrN("agent", EncodeText(record.Agent)));
        insert.Parameters.Add(IntN("definitionVersion", record.DefinitionVersion));
        insert.Parameters.Add(StrN("deployment", EncodeText(record.Deployment)));
        insert.Parameters.Add(StrN("capability", EncodeText(record.Capability)));
        insert.Parameters.Add(StrN("effect", EncodeText(record.Effect)));
        insert.Parameters.Add(StrN("resourceName", EncodeText(record.Resource)));
        insert.Parameters.Add(StrN("policyVersion", EncodeText(record.PolicyVersion)));
        insert.Parameters.Add(IntN("decision", (int?)record.Decision));
        insert.Parameters.Add(StrN("outcome", EncodeText(record.Outcome)));
        insert.Parameters.Add(StrN("reasonCode", EncodeText(record.ReasonCode)));
        insert.Parameters.Add(StrN("actionHash", EncodeText(record.ActionHash)));
        insert.Parameters.Add(RawN("approvalId", record.ApprovalId));
        insert.Parameters.Add(LongN("controlEpoch", record.ControlEpoch));
        insert.Parameters.Add(new OracleParameter("detail", OracleDbType.Blob) { Value = (object?)record.Detail ?? DBNull.Value });
        try
        {
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OracleException exception) when (IsDuplicate(exception))
        {
            return false;
        }
    }

    // Each row is inserted, or locked when it is there already, so a purge that would delete it waits for this
    // write and then sees its record. A row another transaction inserts meanwhile fails the insert, and the next
    // pass locks it.
    private async ValueTask AddAuditRunAttributesAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyList<GovernanceRecord> written,
        CancellationToken cancellationToken)
    {
        var rows = written
            .SelectMany(r => r.RunAttributes.Select(a => (RunId: r.RunId!.Value, a.Key, a.Value)))
            .Distinct()
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }
        rows.Sort(AuditAttributeOrder);
        await using var command = Cmd(
            """
            DECLARE
                present NUMBER;
            BEGIN
                FOR i IN 1 .. :count LOOP
                    LOOP
                        BEGIN
                            SELECT 1 INTO present FROM backwave.agent_audit_run_attributes
                            WHERE run_id = :runIds(i) AND key = :keys(i) AND value = :vals(i)
                            FOR UPDATE;
                            EXIT;
                        EXCEPTION
                            WHEN NO_DATA_FOUND THEN
                                BEGIN
                                    INSERT INTO backwave.agent_audit_run_attributes (run_id, key, value)
                                    VALUES (:runIds(i), :keys(i), :vals(i));
                                    EXIT;
                                EXCEPTION
                                    WHEN DUP_VAL_ON_INDEX THEN
                                        NULL;
                                END;
                        END;
                    END LOOP;
                END LOOP;
            END;
            """,
            connection, transaction);
        AddAuditAttributeTables(command, rows);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        GovernanceRecordQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampPage(query.Limit, nameof(query));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Only the filters the query sets go into the statement, so each one can seek its index. An attribute
        // filter needs every row on the record's run, so a record that names no run matches only an empty set.
        var filters = new List<string> { "a.sequence > :after" };
        var parameters = new List<OracleParameter> { Long("after", query.After) };
        void Exact(string column, Guid? value)
        {
            if (value is { } id)
            {
                filters.Add($"a.{column} = :{column}");
                parameters.Add(Raw(column, id));
            }
        }
        Exact("record_id", query.RecordId);
        Exact("run_id", query.RunId);
        Exact("execution_id", query.ExecutionId);
        Exact("action_id", query.ActionId);
        if (query.Kind is { } kind)
        {
            filters.Add("a.kind = :kind");
            parameters.Add(Int("kind", (int)kind));
        }
        foreach (var (attribute, i) in query.Attributes.Select((a, i) => (a, i)))
        {
            filters.Add(
                $"EXISTS (SELECT 1 FROM backwave.agent_audit_run_attributes r WHERE r.run_id = a.run_id AND r.key = :key{i} AND r.value = :value{i})");
            parameters.Add(Str($"key{i}", attribute.Key));
            parameters.Add(Str($"value{i}", attribute.Value));
        }
        parameters.Add(Int("limit", limit));
        await using var command = Cmd(
            $"""
             SELECT {RecordColumns} FROM backwave.agent_audit a
             WHERE {string.Join("\n  AND ", filters)}
             ORDER BY a.sequence
             FETCH FIRST :limit ROWS ONLY
             """,
            connection);
        command.Parameters.AddRange(parameters.ToArray());
        return await ReadRecordRowsAsync(connection, transaction: null, command, cancellationToken).ConfigureAwait(false);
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
             SELECT {RecordColumns} FROM backwave.agent_audit a
             WHERE a.sequence > :after AND a.kind = 1 AND a.decision = 0{(executionId is null ? "" : " AND a.execution_id = :executionId")}
               AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit o WHERE o.related_id = a.record_id AND o.kind IN (2, 3))
             ORDER BY a.sequence
             FETCH FIRST :limit ROWS ONLY
             """,
            connection);
        command.Parameters.Add(Long("after", after));
        if (executionId is { } execution)
        {
            command.Parameters.Add(Raw("executionId", execution));
        }
        command.Parameters.Add(Int("limit", page));
        return await ReadRecordRowsAsync(connection, transaction: null, command, cancellationToken).ConfigureAwait(false);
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
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await PlaceHoldCoreAsync(connection, ownTransaction, hold, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldPlaceResult> PlaceHoldCoreAsync(
        OracleConnection connection, OracleTransaction transaction, GovernanceHold hold, DateTimeOffset now,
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
        OracleConnection connection, OracleTransaction transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(
            """
            INSERT INTO backwave.agent_audit_holds (hold_id, scope_kind, scope_key, scope_value, actor, reason, placed_at)
            VALUES (:holdId, :scopeKind, :scopeKey, :scopeValue, :actor, :reason, :placedAt)
            """,
            connection, transaction);
        var (kind, key, value) = HoldScopeColumns(hold.Scope);
        insert.Parameters.Add(Raw("holdId", hold.HoldId));
        insert.Parameters.Add(Int("scopeKind", kind));
        insert.Parameters.Add(Str("scopeKey", key));
        insert.Parameters.Add(StrN("scopeValue", value));
        insert.Parameters.Add(Str("actor", hold.Actor));
        insert.Parameters.Add(Clob("reason", EncodeTag(hold.Reason)));
        insert.Parameters.Add(Long("placedAt", now.UtcTicks));
        try
        {
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OracleException exception) when (IsDuplicate(exception))
        {
            return false;
        }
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
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await ReleaseHoldAsync(connection, ownTransaction, holdId, actor, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldReleaseResult> ReleaseHoldAsync(
        OracleConnection connection, OracleTransaction transaction, Guid holdId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var released = OutLong("released");
        var present = OutLong("present");
        await using (var release = Cmd(
            """
            BEGIN
                UPDATE backwave.agent_audit_holds SET released_at = :now, released_by = :actor
                WHERE hold_id = :holdId AND released_at IS NULL;
                :released := SQL%ROWCOUNT;
                SELECT COUNT(*) INTO :present FROM backwave.agent_audit_holds WHERE hold_id = :holdId;
            END;
            """,
            connection, transaction))
        {
            release.Parameters.Add(Long("now", now.UtcTicks));
            release.Parameters.Add(Str("actor", actor));
            release.Parameters.Add(Raw("holdId", holdId));
            release.Parameters.Add(released);
            release.Parameters.Add(present);
            await release.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return (((OracleDecimal)released.Value).ToInt64(), ((OracleDecimal)present.Value).ToInt64()) switch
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
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHoldAsync(connection, transaction: null, holdId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<GovernanceHoldRow?> ReadHoldAsync(
        OracleConnection connection, OracleTransaction? transaction, Guid holdId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {GovernanceHoldColumns} FROM backwave.agent_audit_holds h WHERE h.hold_id = :holdId", connection, transaction);
        command.Parameters.Add(Raw("holdId", holdId));
        await using var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxGovernanceDetailBytes, SingleRow, cancellationToken)
            .ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var hold = new GovernanceHold
        {
            HoldId = ReadGuid(reader, 0),
            Scope = ReadHoldScope(reader, first: 1),
            Actor = reader.GetString(4),
            Reason = DecodeTag(ReadText(reader, 5)),
        };
        return new GovernanceHoldRow(
            hold,
            Instant(reader.GetInt64(6)),
            reader.IsDBNull(7) ? null : Instant(reader.GetInt64(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    // The records of one page, and then the audit attributes of their runs in one more read per thousand runs.
    private async ValueTask<IReadOnlyList<GovernanceRecordRow>> ReadRecordRowsAsync(
        OracleConnection connection, OracleTransaction? transaction, OracleCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<GovernanceRecordRow>();
        await using (var reader = await ExecuteLobReaderAsync(
            command, options.Bounds.MaxGovernanceDetailBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadRecordRow(reader));
            }
        }
        var attributes = new Dictionary<Guid, List<RunAttribute>>();
        foreach (var slice in rows.Select(r => r.Record.RunId).OfType<Guid>().Distinct().Chunk(MaxInListIds))
        {
            await using var read = Cmd(
                $"SELECT run_id, key, value FROM backwave.agent_audit_run_attributes WHERE run_id IN ({ParameterList("r", slice.Length)})",
                connection, transaction);
            AddIdList(read, "r", slice);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var runId = ReadGuid(reader, 0);
                if (!attributes.TryGetValue(runId, out var list))
                {
                    attributes[runId] = list = [];
                }
                list.Add(new RunAttribute(reader.GetString(1), reader.GetString(2)));
            }
        }
        return
        [
            .. rows.Select(row => row.Record.RunId is { } runId && attributes.TryGetValue(runId, out var list)
                ? row with { Record = row.Record with { RunAttributes = list } }
                : row),
        ];
    }

    private static GovernanceRecordRow ReadRecordRow(OracleDataReader reader)
    {
        Guid? Id(int ordinal) => reader.IsDBNull(ordinal) ? null : ReadGuid(reader, ordinal);
        int? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : DecodeTag(reader.GetString(ordinal));
        var record = new GovernanceRecord
        {
            RecordId = ReadGuid(reader, 2),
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
            Detail = reader.IsDBNull(26) ? null : ReadBytes(reader, 26),
        };
        return new GovernanceRecordRow(reader.GetInt64(0), Instant(reader.GetInt64(1)), record);
    }

    private static (int Kind, string Key, string? Value) HoldScopeColumns(GovernanceHoldScope scope) => scope switch
    {
        GovernanceHoldScope.Runs runs => (0, runs.Attribute.Key, runs.Attribute.Value),
        GovernanceHoldScope.Capability capability => (1, capability.Name, null),
        _ => throw new ArgumentException($"The store does not know the hold scope {scope.GetType().Name}.", nameof(scope)),
    };

    private static GovernanceHoldScope ReadHoldScope(OracleDataReader reader, int first)
        => reader.GetInt32(first) == 0
            ? new GovernanceHoldScope.Runs(new RunAttribute(reader.GetString(first + 1), reader.GetString(first + 2)))
            : new GovernanceHoldScope.Capability(reader.GetString(first + 1));

    private static void AddAuditAttributeTables(OracleCommand command, IReadOnlyList<(Guid RunId, string Key, string Value)> rows)
    {
        command.Parameters.Add(Int("count", rows.Count));
        command.Parameters.Add(RawTable("runIds", [.. rows.Select(r => r.RunId)]));
        command.Parameters.Add(StrTable("keys", [.. rows.Select(r => r.Key)], RunAttribute.MaxKeyLength));
        command.Parameters.Add(StrTable("vals", [.. rows.Select(r => r.Value)], RunAttribute.MaxValueLength));
    }

    // PL/SQL index-by tables, so one block can lock rows one statement at a time in the order of the array.
    private static OracleParameter RawTable(string name, IReadOnlyList<Guid> values) => new(name, OracleDbType.Raw)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => value.ToByteArray()).ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => 16)],
    };

    private static OracleParameter StrTable(string name, IReadOnlyList<string> values, int maxLength) => new(name, OracleDbType.Varchar2)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => maxLength)],
    };

    // Oracle stores "" as NULL, so a governance text keeps the CHR(1) encoding of a tag, and "" and null stay
    // apart on read-back.
    private static string? EncodeText(string? value) => value is null ? null : EncodeTag(value);

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, options.Bounds.MaxMonitorPageSize);
    }

    private void RequireExporterId(string exporterId)
    {
        ArgumentException.ThrowIfNullOrEmpty(exporterId);
        if (exporterId.Length > options.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The exporter id is {exporterId.Length} characters, more than the MaxGovernanceTextLength bound of {options.Bounds.MaxGovernanceTextLength}.",
                nameof(exporterId));
        }
    }

    private void RequireWritable(GovernanceRecord record)
    {
        var bounds = options.Bounds;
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
        var bounds = options.Bounds;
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
        if (actor.Length > options.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The actor of {what} is {actor.Length} characters, more than the MaxGovernanceTextLength bound of {options.Bounds.MaxGovernanceTextLength}.",
                nameof(actor));
        }
    }
}
