using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IGovernanceAuditStore
{
    private const string RecordColumns =
        "a.[sequence], a.recorded_at, a.record_id, a.kind, a.run_id, a.segment_id, a.execution_id, a.attempt, a.action_id, "
        + "a.related_id, a.actor_kind, a.actor, a.subject, a.agent, a.definition_version, a.deployment, a.capability, a.effect, "
        + "a.[resource], a.policy_version, a.decision, a.outcome, a.reason_code, a.action_hash, a.approval_id, a.control_epoch, "
        + "a.detail";

    private const string GovernanceHoldColumns =
        "h.hold_id, h.scope_kind, h.scope_key, h.scope_value, h.actor, h.reason, h.placed_at, h.released_at, h.released_by";

    // The control epoch's lock for a decision: a shared lock held to the commit, so an apply or a lift waits for every
    // open decision, and a decision waits for an apply or a lift in flight and then reads the epoch it moved to. It is
    // the first lock a decision takes, so a decision that waits for it holds no job row.
    private const string EpochShareLock =
        "SELECT @bw_epoch = epoch FROM backwave.agent_control_epoch WITH (REPEATABLEREAD, ROWLOCK) WHERE id = 1;";

    // Registers the batch's transaction on the audit commit horizon before a record draws its sequence, and holds
    // the registration to the commit. Every insert batch of agent_audit starts with it. READCOMMITTED reads the row
    // version at any isolation level, so a caller's transaction never blocks the advance's write of the row.
    internal const string RegisterAuditWriter =
        """
        DECLARE @bw_audit_epoch smallint = (SELECT epoch FROM backwave.agent_audit_horizon WITH (READCOMMITTED) WHERE id = 1), @bw_audit_lock int;
        IF @bw_audit_epoch IS NOT NULL
        BEGIN
            IF @@TRANCOUNT = 0
                THROW 51290, N'A governance audit record must be written inside a transaction, so that it registers on the audit commit horizon.', 1;
            IF @bw_audit_epoch = 0
                EXEC @bw_audit_lock = sp_getapplock @Resource = N'backwave.agent_audit.0', @LockMode = 'Shared', @LockOwner = 'Transaction';
            ELSE
                EXEC @bw_audit_lock = sp_getapplock @Resource = N'backwave.agent_audit.1', @LockMode = 'Shared', @LockOwner = 'Transaction';
            IF @bw_audit_lock < 0
                THROW 51290, N'sp_getapplock did not register this transaction on the audit commit horizon, so an export could pass its records.', 1;
        END
        """;

    internal static readonly CommitHorizonLog AuditHorizon = new(
        "backwave.agent_audit", "[sequence]", "agent_audit_horizon", "backwave.agent_audit", RegisterAuditWriter);

    private const string InsertAuditRecord =
        $"""
        {RegisterAuditWriter}
        INSERT INTO backwave.agent_audit
            (record_id, kind, recorded_at, run_id, segment_id, execution_id, attempt, action_id, related_id, actor_kind,
             actor, subject, agent, definition_version, deployment, capability, effect, [resource], policy_version,
             decision, outcome, reason_code, action_hash, approval_id, control_epoch, detail)
        VALUES (@recordId, @kind, @recordedAt, @runId, @segmentId, @executionId, @attempt, @actionId, @relatedId, @actorKind,
                @actor, @subject, @agent, @definitionVersion, @deployment, @capability, @effect, @resource, @policyVersion,
                @decision, @outcome, @reasonCode, @actionHash, @approvalId, @controlEpoch, @detail);
        """;

    // Loads @attributes, a JSON array of audit attribute rows, into @rows with each row's place in the array.
    private const string DeclareAuditAttributeRows =
        """
        DECLARE @rows TABLE (
            ordinal int PRIMARY KEY, run_id uniqueidentifier NOT NULL,
            [key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, [value] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL);
        INSERT INTO @rows (ordinal, run_id, [key], [value])
        SELECT CAST(j.[key] AS int), r.run_id, r.[key], r.[value]
        FROM OPENJSON(@attributes) j
        CROSS APPLY OPENJSON(j.[value]) WITH (run_id uniqueidentifier '$.RunId', [key] nvarchar(64) '$.Key', [value] nvarchar(128) '$.Value') r;
        DECLARE @i int = 0, @n int = (SELECT COUNT(*) FROM @rows), @run uniqueidentifier, @k nvarchar(64), @v nvarchar(128), @present int;
        """;

    // The one order every writer and the purge lock audit run attribute rows in, so no two of them wait for each
    // other in a cycle. A statement that locks a set of rows locks them in no defined order, so each row is locked
    // by a statement of its own in this order.
    private static readonly Comparison<(Guid RunId, string Key, string Value)> AuditAttributeOrder = static (a, b)
        => a.RunId.CompareTo(b.RunId) is var byRun and not 0 ? byRun
            : string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey
            : string.CompareOrdinal(a.Value, b.Value);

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
            transaction, "governance_decision",
            async (connection, ownOrCaller) =>
            {
                var result = await RecordDecisionCoreAsync(connection, ownOrCaller, decision, now, cancellationToken).ConfigureAwait(false);
                return (result, result == GovernanceWriteResult.Recorded);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // Every lock here is held to the commit: the epoch row's shared lock, then the job row of the live attempt.
    private async ValueTask<GovernanceWriteResult> RecordDecisionCoreAsync(
        SqlConnection connection, SqlTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var live = await LockLiveAttemptAsync(
            connection, transaction, EpochShareLock, [], decision.ExecutionId!.Value, decision.Attempt!.Value, now, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("governance-decision", cancellationToken).ConfigureAwait(false);
        return live
            ? await DecideUnderLocksAsync(connection, transaction, decision, now, cancellationToken).ConfigureAwait(false)
            : GovernanceWriteResult.AttemptNotLive;
    }

    // Runs `locksFirst`, the statements that take the locks the caller's order puts before the job row, and then
    // reads the job row with the live predicates under a shared lock held to the commit, so a lease change in flight
    // makes this wait and then read the attempt not live, and none commits after the check. REPEATABLEREAD reads the
    // latest committed row also in a caller's SNAPSHOT transaction. `locksFirst` may assign @bw_epoch, which the
    // batch declares. Returns whether the attempt is live.
    private async ValueTask<bool> LockLiveAttemptAsync(
        SqlConnection connection, SqlTransaction transaction, string locksFirst, SqlParameter[] parameters, Guid jobId,
        int attempt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            DECLARE @bw_epoch bigint;
            {locksFirst}
            SELECT COUNT(*) FROM backwave.jobs WITH (REPEATABLEREAD, ROWLOCK)
            WHERE job_id = @jobId AND state = 2 AND attempt = @attempt AND lease_expiry > @leaseNow;
            """,
            connection, transaction);
        command.Parameters.AddRange(parameters);
        command.Parameters.Add("jobId", SqlDbType.UniqueIdentifier).Value = jobId;
        command.Parameters.Add("attempt", SqlDbType.Int).Value = attempt;
        command.Parameters.Add("leaseNow", SqlDbType.DateTimeOffset).Value = now;
        return (int)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))! == 1;
    }

    // The rest of a decision, under the epoch row and the job row of its live attempt. The epoch is read again under
    // the lock this transaction holds, so it is the one the lock saw, also in a SNAPSHOT transaction, where a plain
    // read would see the snapshot. The approval row is inserted, or locked when another decision has it, so of two
    // transactions that name one approval for two actions only one can commit.
    private async ValueTask<GovernanceWriteResult> DecideUnderLocksAsync(
        SqlConnection connection, SqlTransaction transaction, GovernanceRecord decision, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        bool recorded, epochMoved, approvalUsed;
        await using (var facts = Cmd(
            $"""
             DECLARE @epoch bigint, @stored int, @used int = 0, @held uniqueidentifier, @found int, @try int = 1;
             SELECT @epoch = epoch FROM backwave.agent_control_epoch WITH (REPEATABLEREAD, ROWLOCK) WHERE id = 1;
             -- READCOMMITTED takes no key-range lock under SERIALIZABLE; a record inserted first fails this one's insert.
             SET @stored = CASE WHEN EXISTS (SELECT 1 FROM backwave.agent_audit WITH (READCOMMITTED) WHERE record_id = @recordId) THEN 1 ELSE 0 END;
             IF @approvalId IS NOT NULL AND @stored = 0 AND @epoch = @controlEpoch
             BEGIN
                 WHILE 1 = 1
                 BEGIN
                     SET @found = NULL;
                     SELECT @found = 1, @held = action_id FROM backwave.agent_audit_approvals WITH (UPDLOCK, ROWLOCK)
                     WHERE approval_id = @approvalId;
                     IF @found = 1 BREAK;
                     BEGIN TRY
                         INSERT INTO backwave.agent_audit_approvals (approval_id, action_id) VALUES (@approvalId, @actionId);
                         SET @held = @actionId;
                         BREAK;
                     END TRY
                     BEGIN CATCH
                         IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                     END CATCH;
                     IF @try = {InsertOrLockTries} {InsertOrLockExhausted}
                     SET @try += 1;
                 END;
                 IF NOT ((@held IS NULL AND @actionId IS NULL) OR (@held IS NOT NULL AND @actionId IS NOT NULL AND @held = @actionId))
                     SET @used = 1;
             END;
             SELECT @stored, CASE WHEN @epoch = @controlEpoch THEN 0 ELSE 1 END, @used;
             """,
            connection, transaction))
        {
            facts.Parameters.Add("recordId", SqlDbType.UniqueIdentifier).Value = decision.RecordId;
            facts.Parameters.Add("controlEpoch", SqlDbType.BigInt).Value = decision.ControlEpoch!.Value;
            facts.Parameters.Add("approvalId", SqlDbType.UniqueIdentifier).Value = (object?)decision.ApprovalId ?? DBNull.Value;
            facts.Parameters.Add("actionId", SqlDbType.UniqueIdentifier).Value = (object?)decision.ActionId ?? DBNull.Value;
            try
            {
                await using var reader = await facts.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
                (recorded, epochMoved, approvalUsed) = (reader.GetInt32(0) == 1, reader.GetInt32(1) == 1, reader.GetInt32(2) == 1);
            }
            catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
            {
                throw InsertOrLockGaveUp(exception);
            }
        }
        if (Decided(recorded, epochMoved, approvalUsed, inserted: true) is var refused and not GovernanceWriteResult.Recorded)
        {
            return refused;
        }
        var inserted = await InsertGovernanceRecordsAsync(connection, transaction, [decision], now, cancellationToken).ConfigureAwait(false);
        return Decided(recorded, epochMoved, approvalUsed, inserted.Count == 1);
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
        var inserted = await InWriteTransactionAsync(
            transaction, "governance_append",
            async (connection, ownOrCaller) =>
                (await InsertGovernanceRecordsAsync(connection, ownOrCaller, distinct, now, cancellationToken).ConfigureAwait(false), true),
            cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<Guid>();
        return
        [
            .. records.Select(r => seen.Add(r.RecordId) && inserted.Contains(r.RecordId)
                ? GovernanceWriteResult.Recorded
                : GovernanceWriteResult.AlreadyRecorded),
        ];
    }

    // Inserts the records in list order, and then adds the run attributes of each one written. A record id that is
    // taken fails its insert alone, and the transaction goes on. The records come first, so a repeat adds no
    // attribute row, and the attribute rows come after every record in one sorted pass, as the purge locks them.
    private async ValueTask<HashSet<Guid>> InsertGovernanceRecordsAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<GovernanceRecord> records, DateTimeOffset now,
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

    // The capability column is nvarchar(450), and the store's bounds keep a capability within it.
    private async ValueTask<bool> TryInsertRecordAsync(
        SqlConnection connection, SqlTransaction transaction, GovernanceRecord record, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(InsertAuditRecord, connection, transaction);
        var parameters = insert.Parameters;
        parameters.Add("recordId", SqlDbType.UniqueIdentifier).Value = record.RecordId;
        parameters.Add("kind", SqlDbType.Int).Value = (int)record.Kind;
        parameters.Add("recordedAt", SqlDbType.BigInt).Value = now.UtcTicks;
        parameters.Add("runId", SqlDbType.UniqueIdentifier).Value = (object?)record.RunId ?? DBNull.Value;
        parameters.Add("segmentId", SqlDbType.UniqueIdentifier).Value = (object?)record.SegmentId ?? DBNull.Value;
        parameters.Add("executionId", SqlDbType.UniqueIdentifier).Value = (object?)record.ExecutionId ?? DBNull.Value;
        parameters.Add("attempt", SqlDbType.Int).Value = (object?)record.Attempt ?? DBNull.Value;
        parameters.Add("actionId", SqlDbType.UniqueIdentifier).Value = (object?)record.ActionId ?? DBNull.Value;
        parameters.Add("relatedId", SqlDbType.UniqueIdentifier).Value = (object?)record.RelatedId ?? DBNull.Value;
        parameters.Add("actorKind", SqlDbType.Int).Value = (object?)(int?)record.ActorKind ?? DBNull.Value;
        parameters.Add("actor", SqlDbType.NVarChar, -1).Value = (object?)record.Actor ?? DBNull.Value;
        parameters.Add("subject", SqlDbType.NVarChar, -1).Value = (object?)record.Subject ?? DBNull.Value;
        parameters.Add("agent", SqlDbType.NVarChar, -1).Value = (object?)record.Agent ?? DBNull.Value;
        parameters.Add("definitionVersion", SqlDbType.Int).Value = (object?)record.DefinitionVersion ?? DBNull.Value;
        parameters.Add("deployment", SqlDbType.NVarChar, -1).Value = (object?)record.Deployment ?? DBNull.Value;
        parameters.Add("capability", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = (object?)record.Capability ?? DBNull.Value;
        parameters.Add("effect", SqlDbType.NVarChar, -1).Value = (object?)record.Effect ?? DBNull.Value;
        parameters.Add("resource", SqlDbType.NVarChar, -1).Value = (object?)record.Resource ?? DBNull.Value;
        parameters.Add("policyVersion", SqlDbType.NVarChar, -1).Value = (object?)record.PolicyVersion ?? DBNull.Value;
        parameters.Add("decision", SqlDbType.Int).Value = (object?)(int?)record.Decision ?? DBNull.Value;
        parameters.Add("outcome", SqlDbType.NVarChar, -1).Value = (object?)record.Outcome ?? DBNull.Value;
        parameters.Add("reasonCode", SqlDbType.NVarChar, -1).Value = (object?)record.ReasonCode ?? DBNull.Value;
        parameters.Add("actionHash", SqlDbType.NVarChar, -1).Value = (object?)record.ActionHash ?? DBNull.Value;
        parameters.Add("approvalId", SqlDbType.UniqueIdentifier).Value = (object?)record.ApprovalId ?? DBNull.Value;
        parameters.Add("controlEpoch", SqlDbType.BigInt).Value = (object?)record.ControlEpoch ?? DBNull.Value;
        parameters.Add("detail", SqlDbType.VarBinary, -1).Value = (object?)record.Detail ?? DBNull.Value;
        try
        {
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqlException exception) when (IsDuplicate(exception))
        {
            return false;
        }
    }

    // Each row is inserted, or locked when it is there already, so a purge that would delete it waits for this
    // write and then sees its record. A row another transaction inserts meanwhile fails the insert, and the next
    // pass locks it. The lock read compares the text and its length, as the primary key does, so a row the key refuses is found.
    private async ValueTask AddAuditRunAttributesAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<GovernanceRecord> written,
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
            $"""
             {DeclareAuditAttributeRows}
             DECLARE @try int;
             WHILE @i < @n
             BEGIN
                 SELECT @run = run_id, @k = [key], @v = [value] FROM @rows WHERE ordinal = @i;
                 SET @try = 1;
                 WHILE 1 = 1
                 BEGIN
                     SET @present = NULL;
                     SELECT @present = 1 FROM backwave.agent_audit_run_attributes WITH (UPDLOCK, ROWLOCK)
                     WHERE run_id = @run AND {SameText("[key]", "@k")} AND {SameText("[value]", "@v")};
                     IF @present = 1 BREAK;
                     BEGIN TRY
                         INSERT INTO backwave.agent_audit_run_attributes (run_id, [key], [value]) VALUES (@run, @k, @v);
                         BREAK;
                     END TRY
                     BEGIN CATCH
                         IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                     END CATCH;
                     IF @try = {InsertOrLockTries} {InsertOrLockExhausted}
                     SET @try += 1;
                 END;
                 SET @i += 1;
             END;
             """,
            connection, transaction);
        command.Parameters.Add("attributes", SqlDbType.NVarChar, -1).Value = AuditAttributesJson(rows);
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
        {
            throw InsertOrLockGaveUp(exception);
        }
    }

    private static string AuditAttributesJson(IEnumerable<(Guid RunId, string Key, string Value)> rows)
        => JsonSerializer.Serialize(rows.Select(r => new { r.RunId, r.Key, r.Value }));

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
        var filters = new List<string> { "a.[sequence] > @after" };
        var parameters = new List<SqlParameter> { new("after", SqlDbType.BigInt) { Value = query.After } };
        void Exact(string column, Guid? value)
        {
            if (value is { } id)
            {
                filters.Add($"a.{column} = @{column}");
                parameters.Add(new SqlParameter(column, SqlDbType.UniqueIdentifier) { Value = id });
            }
        }
        Exact("record_id", query.RecordId);
        Exact("run_id", query.RunId);
        Exact("execution_id", query.ExecutionId);
        Exact("action_id", query.ActionId);
        if (query.Kind is { } kind)
        {
            filters.Add("a.kind = @kind");
            parameters.Add(new SqlParameter("kind", SqlDbType.Int) { Value = (int)kind });
        }
        foreach (var (attribute, i) in query.Attributes.Select((a, i) => (a, i)))
        {
            filters.Add(
                $"EXISTS (SELECT 1 FROM backwave.agent_audit_run_attributes r WHERE r.run_id = a.run_id AND {SameText("r.[key]", $"@key{i}")} AND {SameText("r.[value]", $"@value{i}")})");
            parameters.Add(new SqlParameter($"key{i}", SqlDbType.NVarChar, RunAttribute.MaxKeyLength) { Value = attribute.Key });
            parameters.Add(new SqlParameter($"value{i}", SqlDbType.NVarChar, RunAttribute.MaxValueLength) { Value = attribute.Value });
        }
        parameters.Add(new SqlParameter("limit", SqlDbType.Int) { Value = limit });
        await using var command = Cmd(
            $"""
             SELECT TOP (@limit) {RecordColumns} FROM backwave.agent_audit a
             WHERE {string.Join("\n  AND ", filters)}
             ORDER BY a.[sequence]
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
             SELECT TOP (@limit) {RecordColumns} FROM backwave.agent_audit a
             WHERE a.[sequence] > @after AND a.kind = 1 AND a.decision = 0{(executionId is null ? "" : " AND a.execution_id = @executionId")}
               AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit o WHERE o.related_id = a.record_id AND o.kind IN (2, 3))
             ORDER BY a.[sequence]
             """,
            connection);
        command.Parameters.Add("after", SqlDbType.BigInt).Value = after;
        if (executionId is { } execution)
        {
            command.Parameters.Add("executionId", SqlDbType.UniqueIdentifier).Value = execution;
        }
        command.Parameters.Add("limit", SqlDbType.Int).Value = page;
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
        await using var ownTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await PlaceHoldCoreAsync(connection, ownTransaction, hold, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldPlaceResult> PlaceHoldCoreAsync(
        SqlConnection connection, SqlTransaction transaction, GovernanceHold hold, DateTimeOffset now,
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
        SqlConnection connection, SqlTransaction transaction, GovernanceHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var insert = Cmd(
            """
            INSERT INTO backwave.agent_audit_holds (hold_id, scope_kind, scope_key, scope_value, actor, reason, placed_at)
            VALUES (@holdId, @scopeKind, @scopeKey, @scopeValue, @actor, @reason, @placedAt)
            """,
            connection, transaction);
        var (kind, key, value) = HoldScopeColumns(hold.Scope);
        insert.Parameters.Add("holdId", SqlDbType.UniqueIdentifier).Value = hold.HoldId;
        insert.Parameters.Add("scopeKind", SqlDbType.Int).Value = kind;
        insert.Parameters.Add("scopeKey", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = key;
        insert.Parameters.Add("scopeValue", SqlDbType.NVarChar, RunAttribute.MaxValueLength).Value = (object?)value ?? DBNull.Value;
        insert.Parameters.Add("actor", SqlDbType.NVarChar, -1).Value = hold.Actor;
        insert.Parameters.Add("reason", SqlDbType.NVarChar, -1).Value = hold.Reason;
        insert.Parameters.Add("placedAt", SqlDbType.BigInt).Value = now.UtcTicks;
        try
        {
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqlException exception) when (IsDuplicate(exception))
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
        await using var ownTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await ReleaseHoldAsync(connection, ownTransaction, holdId, actor, now, cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<GovernanceHoldReleaseResult> ReleaseHoldAsync(
        SqlConnection connection, SqlTransaction transaction, Guid holdId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var release = Cmd(
            """
            DECLARE @released int;
            UPDATE backwave.agent_audit_holds SET released_at = @now, released_by = @actor
            WHERE hold_id = @holdId AND released_at IS NULL;
            SET @released = @@ROWCOUNT;
            SELECT @released, CASE WHEN EXISTS (SELECT 1 FROM backwave.agent_audit_holds WHERE hold_id = @holdId) THEN 1 ELSE 0 END;
            """,
            connection, transaction);
        release.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
        release.Parameters.Add("actor", SqlDbType.NVarChar, -1).Value = actor;
        release.Parameters.Add("holdId", SqlDbType.UniqueIdentifier).Value = holdId;
        await using var reader = await release.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0), reader.GetInt32(1)) switch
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
        SqlConnection connection, SqlTransaction? transaction, Guid holdId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {GovernanceHoldColumns} FROM backwave.agent_audit_holds h WHERE h.hold_id = @holdId", connection, transaction);
        command.Parameters.Add("holdId", SqlDbType.UniqueIdentifier).Value = holdId;
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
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

    // The records of one page, and then the audit attributes of their runs in one more read.
    private async ValueTask<IReadOnlyList<GovernanceRecordRow>> ReadRecordRowsAsync(
        SqlConnection connection, SqlTransaction? transaction, SqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<GovernanceRecordRow>();
        await using (var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadRecordRow(reader));
            }
        }
        var attributes = (await ReadAuditRunAttributesAsync(
                connection, transaction, [.. rows.Select(r => r.Record.RunId).OfType<Guid>().Distinct()], cancellationToken)
            .ConfigureAwait(false))
            .GroupBy(a => a.RunId)
            .ToDictionary(g => g.Key, g => g.Select(a => new RunAttribute(a.Key, a.Value)).ToList());
        return
        [
            .. rows.Select(row => row.Record.RunId is { } runId && attributes.TryGetValue(runId, out var list)
                ? row with { Record = row.Record with { RunAttributes = list } }
                : row),
        ];
    }

    // The audit attributes of these runs, in the order the writers lock them.
    private async ValueTask<List<(Guid RunId, string Key, string Value)>> ReadAuditRunAttributesAsync(
        SqlConnection connection, SqlTransaction? transaction, IReadOnlyCollection<Guid> runs, CancellationToken cancellationToken)
    {
        var attributes = new List<(Guid RunId, string Key, string Value)>();
        if (runs.Count == 0)
        {
            return attributes;
        }
        await using (var read = Cmd(
            """
            SELECT t.run_id, t.[key], t.[value]
            FROM OPENJSON(@runs) WITH (id uniqueidentifier '$') r
            INNER LOOP JOIN backwave.agent_audit_run_attributes t ON t.run_id = r.id
            """,
            connection, transaction))
        {
            read.Parameters.Add("runs", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(runs);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                attributes.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            }
        }
        attributes.Sort(AuditAttributeOrder);
        return attributes;
    }

    private static GovernanceRecordRow ReadRecordRow(SqlDataReader reader)
    {
        Guid? Id(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);
        int? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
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
        };
        return new GovernanceRecordRow(reader.GetInt64(0), Instant(reader.GetInt64(1)), record);
    }

    private static (int Kind, string Key, string? Value) HoldScopeColumns(GovernanceHoldScope scope) => scope switch
    {
        GovernanceHoldScope.Runs runs => (0, runs.Attribute.Key, runs.Attribute.Value),
        GovernanceHoldScope.Capability capability => (1, capability.Name, null),
        _ => throw new ArgumentException($"The store does not know the hold scope {scope.GetType().Name}.", nameof(scope)),
    };

    private static GovernanceHoldScope ReadHoldScope(SqlDataReader reader, int first)
        => reader.GetInt32(first) == 0
            ? new GovernanceHoldScope.Runs(new RunAttribute(reader.GetString(first + 1), reader.GetString(first + 2)))
            : new GovernanceHoldScope.Capability(reader.GetString(first + 1));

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
