using System.Data.Common;
using System.Security.Cryptography;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : ISignalInboxStore
{
    private const string BareSignalColumns =
        "workflow_id, sequence, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, sender, "
        + "received_at, expires_at, consumed_by, disposition, consumed_at";

    private const string HoldColumns =
        "h.workflow_id, h.deciding_slot_id, h.successor_job_id, h.reason, h.wait_key, h.control_id, h.deadline, h.decided_at";

    // A signal that has not expired at $now, written as the pending indexes write it.
    private static string PendingAt(string expiresAt) => $"COALESCE({expiresAt}, 9223372036854775807) > $now";

    /// <inheritdoc/>
    public ValueTask<SignalPostResult> PostSignalAsync(
        SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        RequireSignalKey(signal.WaitKey, nameof(SignalPost.WaitKey));
        RequireSignalKey(signal.DedupeKey, nameof(SignalPost.DedupeKey));
        if (signal.Payload.Length > _options.Bounds.MaxSignalPayloadBytes)
        {
            throw new ArgumentException(
                $"A signal payload is {signal.Payload.Length} bytes, more than the MaxSignalPayloadBytes bound of {_options.Bounds.MaxSignalPayloadBytes}.",
                nameof(signal));
        }
        var hash = SHA256.HashData(signal.Payload.Span);
        return InWriteTransactionAsync(
            transaction,
            (connection, ownOrCaller, hintQueues) => PostSignalCoreAsync(connection, ownOrCaller, signal, hash, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(SignalPostResult Result, bool Wrote)> PostSignalCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var facts = await ReadPostAsync(connection, transaction, signal, now, cancellationToken).ConfigureAwait(false);
        var (result, wake) = DecidePost(facts, signal.WaitKey, hash, _options.Bounds.MaxPendingSignalsPerRun);
        if (wake)
        {
            await WakeWaitingSuccessorsAsync(connection, transaction, facts!.Segment, signal.WaitKey, now, hintQueues, cancellationToken)
                .ConfigureAwait(false);
        }
        if (result == SignalPostResult.Posted)
        {
            await StoreSignalAsync(
                connection, transaction, signal with { WorkflowId = facts!.Segment }, hash, now,
                replacesExpiredUntakenSignal: facts.Same is not null, cancellationToken)
                .ConfigureAwait(false);
        }
        return (result, result is SignalPostResult.Posted or SignalPostResult.AlreadyPresent);
    }

    private async ValueTask<PostFacts?> ReadPostAsync(
        SqliteConnection connection, SqliteTransaction transaction, SignalPost signal, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            SELECT w.workflow_id,
                   w.cancelled_at IS NULL,
                   EXISTS (SELECT 1 FROM backwave_jobs j
                           WHERE j.workflow_id = w.workflow_id
                             AND j.state IN ({(int)JobState.Scheduled}, {(int)JobState.AwaitingParent}, {(int)JobState.Leased})),
                   s.wait_key, s.payload_hash,
                   s.consumed_by IS NOT NULL OR s.expires_at IS NULL OR s.expires_at > $now,
                   s.consumed_by IS NULL AND (s.expires_at IS NULL OR s.expires_at > $now),
                   t.wait_key, t.payload_hash,
                   (SELECT count(*) FROM (
                       SELECT 1 FROM backwave_agent_signals p
                       WHERE p.run_id = $runId AND p.consumed_by IS NULL AND {PendingAt("p.expires_at")}
                       LIMIT $cap))
            FROM {CurrentSegment} segment
            JOIN backwave_workflows w ON w.workflow_id = segment.workflow_id
            LEFT JOIN backwave_agent_signals s ON s.run_id = $runId AND s.dedupe_key = $dedupeKey
            LEFT JOIN backwave_agent_taken_keys t ON t.run_id = $runId AND t.dedupe_key = $dedupeKey
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(signal.RunId));
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(signal.WorkflowId));
        command.Parameters.AddWithValue("$dedupeKey", signal.DedupeKey);
        command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        command.Parameters.AddWithValue("$cap", _options.Bounds.MaxPendingSignalsPerRun);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var same = reader.IsDBNull(3)
            ? null
            : new StoredDedupe(reader.GetString(3), (byte[])reader[4], reader.GetBoolean(5), reader.GetBoolean(6));
        var taken = reader.IsDBNull(7)
            ? null
            : new StoredDedupe(reader.GetString(7), (byte[])reader[8], Present: true, Pending: false);
        return new PostFacts(
            SqliteValueCodec.ToGuid(reader.GetString(0)), reader.GetBoolean(1), reader.GetBoolean(2), same, taken, reader.GetInt64(9));
    }

    private static (SignalPostResult Result, bool Wake) DecidePost(PostFacts? facts, string waitKey, byte[] hash, int cap)
    {
        if (facts is not { Open: true, Live: true })
        {
            return (SignalPostResult.RunEnded, false);
        }
        if ((facts.Same is { Present: true } ? facts.Same : facts.Taken) is { } same)
        {
            return same.WaitKey == waitKey && same.PayloadHash.AsSpan().SequenceEqual(hash)
                ? (SignalPostResult.AlreadyPresent, same.Pending)
                : (SignalPostResult.Conflict, false);
        }
        return facts.PendingCount >= cap ? (SignalPostResult.InboxFull, false) : (SignalPostResult.Posted, true);
    }

    private async ValueTask WakeWaitingSuccessorsAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid workflowId, string waitKey, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            UPDATE backwave_jobs SET due_time = $now
            WHERE job_id IN (SELECT h.successor_job_id FROM backwave_agent_holds h
                             WHERE h.workflow_id = $workflowId AND h.reason = {(int)HoldReason.Wait} AND h.wait_key = $waitKey)
              AND state IN ({(int)JobState.Scheduled}, {(int)JobState.AwaitingParent}) AND due_time > $now
            RETURNING state, queue
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        command.Parameters.AddWithValue("$waitKey", waitKey);
        command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if ((JobState)reader.GetInt32(0) == JobState.Scheduled)
            {
                hintQueues.Add(reader.GetString(1));
            }
        }
    }

    private async ValueTask StoreSignalAsync(
        SqliteConnection connection, SqliteTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        bool replacesExpiredUntakenSignal, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            (replacesExpiredUntakenSignal ? "DELETE FROM backwave_agent_signals WHERE run_id = $runId AND dedupe_key = $dedupeKey;\n" : "") +
            """
            INSERT INTO backwave_agent_signals
                (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, sender, received_at, expires_at)
            VALUES ($workflowId, $runId, $signalId, $waitKey, $dedupeKey, $hash, $payload, $sender, $receivedAt, $expiresAt)
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(signal.WorkflowId));
        command.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(signal.RunId));
        command.Parameters.AddWithValue("$signalId", SqliteValueCodec.ToText(signal.SignalId));
        command.Parameters.AddWithValue("$waitKey", signal.WaitKey);
        command.Parameters.AddWithValue("$dedupeKey", signal.DedupeKey);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$payload", signal.Payload.ToArray());
        command.Parameters.AddWithValue("$sender", (object?)signal.Sender ?? DBNull.Value);
        command.Parameters.AddWithValue("$receivedAt", SqliteValueCodec.ToTicks(now));
        command.Parameters.AddWithValue("$expiresAt", signal.ExpiresAt is { } expiresAt ? SqliteValueCodec.ToTicks(expiresAt) : DBNull.Value);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireSignalKey(request.WaitKey, nameof(WaitRequest.WaitKey));
        return InWriteTransactionAsync(
            transaction: null,
            (connection, ownOrCaller, hintQueues) => DecideCoreAsync(connection, ownOrCaller, request, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(WaitDecision Decision, bool Wrote)> DecideCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, WaitRequest request, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var slot = await ReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken).ConfigureAwait(false);
        if (DecideRefusal(slot, request.WorkflowId) is { } refused)
        {
            return (refused, false);
        }
        if (await ClaimSignalAsync(connection, transaction, request, now, cancellationToken).ConfigureAwait(false) is { } claimed)
        {
            return (new WaitDecision.Claimed(claimed), true);
        }
        if (request.Deadline is { } deadline && now >= deadline)
        {
            await using var timeout = Cmd(
                "INSERT INTO backwave_agent_timeouts (workflow_id, slot_id) VALUES ($workflowId, $slotId)", connection, transaction);
            timeout.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(request.WorkflowId));
            timeout.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(request.SlotId));
            await timeout.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return (new WaitDecision.TimedOut(), true);
        }
        var held = await WriteHoldAsync(
            connection, transaction, request.Successor,
            new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = HoldReason.Wait,
                WaitKey = request.WaitKey,
                Deadline = request.Deadline,
                DecidedAt = now,
            },
            now, hintQueues, cancellationToken).ConfigureAwait(false);
        return (held, held is WaitDecision.Held);
    }

    private async ValueTask<InboxSignal?> ClaimSignalAsync(
        SqliteConnection connection, SqliteTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        InboxSignal claimed;
        await using (var claim = Cmd(
            $"""
            UPDATE backwave_agent_signals SET consumed_by = $slotId, disposition = {(int)SignalDisposition.Consumed}, consumed_at = $now
            WHERE sequence = (
                SELECT min(sequence) FROM backwave_agent_signals
                WHERE workflow_id = $workflowId AND consumed_by IS NULL AND {PendingAt("expires_at")}
                  AND wait_key = $waitKey AND ($deadline IS NULL OR received_at <= $deadline))
            RETURNING {BareSignalColumns}
            """,
            connection, transaction))
        {
            claim.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(request.WorkflowId));
            claim.Parameters.AddWithValue("$waitKey", request.WaitKey);
            claim.Parameters.AddWithValue("$deadline", request.Deadline is { } deadline ? SqliteValueCodec.ToTicks(deadline) : DBNull.Value);
            claim.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
            claim.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(request.SlotId));
            await using var reader = await claim.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            claimed = ReadSignal(reader);
        }

        await using var taken = Cmd(
            """
            INSERT INTO backwave_agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash)
            VALUES ($runId, $dedupeKey, $waitKey, $hash)
            ON CONFLICT (run_id, dedupe_key) DO UPDATE SET wait_key = excluded.wait_key, payload_hash = excluded.payload_hash
            """,
            connection, transaction);
        taken.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(claimed.RunId));
        taken.Parameters.AddWithValue("$dedupeKey", claimed.DedupeKey);
        taken.Parameters.AddWithValue("$waitKey", claimed.WaitKey);
        taken.Parameters.AddWithValue("$hash", claimed.PayloadHash.ToArray());
        await taken.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return claimed;
    }

    /// <inheritdoc/>
    public ValueTask<WaitDecision> HoldAsync(
        ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Reason == HoldReason.Wait)
        {
            throw new ArgumentException("A control or a budget holds a run as Paused, Quarantined, or BudgetExhausted, not Wait.", nameof(request));
        }
        return InWriteTransactionAsync(
            transaction,
            (connection, ownOrCaller, hintQueues) => HoldCoreAsync(connection, ownOrCaller, request, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(WaitDecision Decision, bool Wrote)> HoldCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, ControlHoldRequest request, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var slot = await ReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken).ConfigureAwait(false);
        if (HoldRefusal(slot, request.WorkflowId, (request.Attempt, now)) is { } refused)
        {
            return (refused, false);
        }
        var held = await WriteHoldAsync(
            connection, transaction, request.Successor,
            new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = request.Reason,
                ControlId = request.ControlId,
                DecidedAt = now,
            },
            now, hintQueues, cancellationToken).ConfigureAwait(false);
        if (held is not WaitDecision.Held)
        {
            return (held, false);
        }
        await using var pass = Cmd(
            $"""
            UPDATE backwave_agent_signals SET consumed_by = $successorId
            WHERE workflow_id = $workflowId AND consumed_by = $slotId AND disposition = {(int)SignalDisposition.Consumed};
            UPDATE backwave_agent_timeouts SET slot_id = $successorId WHERE workflow_id = $workflowId AND slot_id = $slotId
            """,
            connection, transaction);
        pass.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(request.WorkflowId));
        pass.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(request.SlotId));
        pass.Parameters.AddWithValue("$successorId", SqliteValueCodec.ToText(request.Successor.JobId));
        await pass.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (held, true);
    }

    private async ValueTask<WaitDecision> WriteHoldAsync(
        SqliteConnection connection, SqliteTransaction transaction, NewJob successor, RunHold hold, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var append = new WorkflowDefinition { WorkflowId = hold.WorkflowId, Members = [successor], IsAppend = true }
            .WithDistinctParents();
        var (appended, appendHints) = await EnqueueWorkflowCoreAsync(connection, transaction, append, now, cancellationToken)
            .ConfigureAwait(false);
        switch (appended)
        {
            case WorkflowEnqueueResult.Ok:
                hintQueues.UnionWith(appendHints);
                break;
            case WorkflowEnqueueResult.DuplicateMember:
                await using (var move = Cmd(
                    $"""
                    UPDATE backwave_jobs SET due_time = $due
                    WHERE job_id = $id AND workflow_id = $workflowId AND state IN ({(int)JobState.Scheduled}, {(int)JobState.AwaitingParent})
                    """,
                    connection, transaction))
                {
                    move.Parameters.AddWithValue("$id", SqliteValueCodec.ToText(successor.JobId));
                    move.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(hold.WorkflowId));
                    move.Parameters.AddWithValue("$due", SqliteValueCodec.ToTicks(successor.DueTime));
                    await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                break;
            case WorkflowEnqueueResult.WorkflowCancelled or WorkflowEnqueueResult.WorkflowNotFound:
                return new WaitDecision.RunEnded();
            default:
                throw new InvalidOperationException(
                    $"The successor {successor.JobId} of slot {hold.DecidingSlotId} was rejected: {appended}.");
        }

        await using var insert = Cmd(
            """
            INSERT INTO backwave_agent_holds
                (workflow_id, deciding_slot_id, successor_job_id, reason, wait_key, control_id, deadline, decided_at)
            VALUES ($workflowId, $slotId, $successorId, $reason, $waitKey, $controlId, $deadline, $decidedAt)
            """,
            connection, transaction);
        insert.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(hold.WorkflowId));
        insert.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(hold.DecidingSlotId));
        insert.Parameters.AddWithValue("$successorId", SqliteValueCodec.ToText(hold.SuccessorJobId));
        insert.Parameters.AddWithValue("$reason", (int)hold.Reason);
        insert.Parameters.AddWithValue("$waitKey", (object?)hold.WaitKey ?? DBNull.Value);
        insert.Parameters.AddWithValue("$controlId", IdOrNull(hold.ControlId));
        insert.Parameters.AddWithValue("$deadline", hold.Deadline is { } deadline ? SqliteValueCodec.ToTicks(deadline) : DBNull.Value);
        insert.Parameters.AddWithValue("$decidedAt", SqliteValueCodec.ToTicks(hold.DecidedAt));
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return new WaitDecision.Held(hold);
    }

    private async ValueTask<SlotFacts> ReadSlotAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid workflowId, Guid slotId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            SELECT EXISTS (SELECT 1 FROM backwave_workflows WHERE workflow_id = $workflowId),
                   EXISTS (SELECT 1 FROM backwave_agent_timeouts WHERE workflow_id = $workflowId AND slot_id = $slotId),
                   j.workflow_id, j.state, j.attempt, j.lease_expiry, j.cancel_requested
            FROM (SELECT 1) one
            LEFT JOIN backwave_jobs j ON j.job_id = $slotId;
            SELECT {BareSignalColumns} FROM backwave_agent_signals
            WHERE workflow_id = $workflowId AND consumed_by = $slotId AND disposition = {(int)SignalDisposition.Consumed}
            ORDER BY sequence
            LIMIT 1;
            SELECT {HoldColumns} FROM backwave_agent_holds h
            WHERE h.workflow_id = $workflowId AND h.deciding_slot_id = $slotId
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        command.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(slotId));
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var (workflowPresent, timedOut) = (reader.GetBoolean(0), reader.GetBoolean(1));
        var lease = reader.IsDBNull(3)
            ? null
            : new SlotLease(
                reader.IsDBNull(2) ? null : SqliteValueCodec.ToGuid(reader.GetString(2)),
                (JobState)reader.GetInt32(3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(5)),
                reader.GetBoolean(6));
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var claim = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSignal(reader) : null;
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var hold = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadHold(reader) : null;
        return new SlotFacts(workflowPresent, claim, timedOut, hold, lease);
    }

    private static WaitDecision? DecideRefusal(SlotFacts slot, Guid workflowId)
    {
        if (slot.Claim is { } claim)
        {
            return new WaitDecision.Claimed(claim);
        }
        return slot.TimedOut ? new WaitDecision.TimedOut() : HoldRefusal(slot, workflowId);
    }

    private static WaitDecision? HoldRefusal(SlotFacts slot, Guid workflowId, (int Attempt, DateTimeOffset Now)? holder = null)
    {
        if (!slot.WorkflowPresent)
        {
            return new WaitDecision.RunEnded();
        }
        if (slot.Hold is { } held)
        {
            return new WaitDecision.Held(held);
        }
        if (slot.Lease is not { State: JobState.Leased } lease || lease.WorkflowId != workflowId
            || holder is { } asking && (lease.Attempt != asking.Attempt || lease.Expiry <= asking.Now))
        {
            return new WaitDecision.NotLive();
        }
        return lease.CancelRequested ? new WaitDecision.RunEnded() : null;
    }

    /// <inheritdoc/>
    public ValueTask<SignalDenyResult> DenySignalAsync(
        Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
        => InWriteTransactionAsync(
            transaction,
            (connection, ownOrCaller, _) => DenySignalCoreAsync(connection, ownOrCaller, workflowId, slotId, signalId, cancellationToken),
            cancellationToken);

    private async ValueTask<(SignalDenyResult Result, bool Wrote)> DenySignalCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid workflowId, Guid slotId, Guid signalId,
        CancellationToken cancellationToken)
    {
        DenyFacts facts;
        await using (var read = Cmd(
            """
            SELECT s.sequence, s.consumed_by, s.disposition, j.workflow_id, j.state
            FROM (SELECT 1) one
            LEFT JOIN (
                SELECT sequence, consumed_by, disposition FROM backwave_agent_signals
                WHERE workflow_id = $workflowId AND signal_id = $signalId
                ORDER BY sequence
                LIMIT 1) s ON 1
            LEFT JOIN backwave_jobs j ON j.job_id = $slotId
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
            read.Parameters.AddWithValue("$signalId", SqliteValueCodec.ToText(signalId));
            read.Parameters.AddWithValue("$slotId", SqliteValueCodec.ToText(slotId));
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            facts = new DenyFacts(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.IsDBNull(1) ? null : SqliteValueCodec.ToGuid(reader.GetString(1)),
                reader.IsDBNull(2) ? null : (SignalDisposition)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : SqliteValueCodec.ToGuid(reader.GetString(3)),
                reader.IsDBNull(4) ? null : (JobState)reader.GetInt32(4));
        }
        if (DenyRefusal(facts, workflowId, slotId) is { } refused)
        {
            return (refused, false);
        }
        await using var deny = Cmd(
            $"UPDATE backwave_agent_signals SET disposition = {(int)SignalDisposition.Denied} WHERE sequence = $sequence",
            connection, transaction);
        deny.Parameters.AddWithValue("$sequence", facts.Sequence!.Value);
        await deny.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (SignalDenyResult.Denied, true);
    }

    private static SignalDenyResult? DenyRefusal(DenyFacts facts, Guid workflowId, Guid slotId)
    {
        if (facts is { Disposition: SignalDisposition.Denied } && facts.ConsumedBy == slotId)
        {
            return SignalDenyResult.Denied;
        }
        if (facts.SlotWorkflowId != workflowId || facts.SlotState != JobState.Leased)
        {
            return SignalDenyResult.NotLive;
        }
        return facts is { Disposition: SignalDisposition.Consumed } && facts.ConsumedBy == slotId ? null : SignalDenyResult.NotClaimed;
    }

    /// <inheritdoc/>
    public ValueTask<int> ExpireSignalsAsync(
        Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        RequireSignalKey(waitKey, nameof(waitKey));
        return InWriteTransactionAsync(
            transaction,
            (connection, ownOrCaller, _) => ExpireSignalsCoreAsync(connection, ownOrCaller, runId, waitKey, throughSequence, now, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(int Result, bool Wrote)> ExpireSignalsCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid runId, string waitKey, long throughSequence,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            UPDATE backwave_agent_signals SET expires_at = $now
            WHERE run_id = $runId AND consumed_by IS NULL AND {PendingAt("expires_at")}
              AND wait_key = $waitKey AND sequence <= $through
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(runId));
        command.Parameters.AddWithValue("$waitKey", waitKey);
        command.Parameters.AddWithValue("$through", throughSequence);
        command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        var expired = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (expired, expired > 0);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
    {
        RequireSignalKey(waitKey, nameof(waitKey));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {BareSignalColumns} FROM backwave_agent_signals WHERE run_id = $runId AND wait_key = $waitKey ORDER BY sequence",
            connection);
        command.Parameters.AddWithValue("$runId", SqliteValueCodec.ToText(runId));
        command.Parameters.AddWithValue("$waitKey", waitKey);
        return await ReadAllAsync(command, ReadSignal, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        var page = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {HoldColumns} FROM backwave_agent_holds h
            JOIN backwave_jobs j ON j.job_id = h.successor_job_id
            WHERE h.control_id = $controlId AND h.deciding_slot_id > $after
              AND j.state IN ({(int)JobState.Scheduled}, {(int)JobState.AwaitingParent}) AND j.due_time > $now
            ORDER BY h.deciding_slot_id
            LIMIT $limit
            """,
            connection);
        command.Parameters.AddWithValue("$controlId", SqliteValueCodec.ToText(controlId));
        command.Parameters.AddWithValue("$after", PageCursor(after));
        command.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        command.Parameters.AddWithValue("$limit", page);
        return await ReadAllAsync(command, ReadHold, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {BareSignalColumns} FROM backwave_agent_signals WHERE workflow_id = $workflowId ORDER BY sequence",
            connection);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        return await ReadAllAsync(command, ReadSignal, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {HoldColumns} FROM backwave_agent_holds h WHERE h.workflow_id = $workflowId ORDER BY h.sequence",
            connection);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        return await ReadAllAsync(command, ReadHold, cancellationToken).ConfigureAwait(false);
    }

    private static InboxSignal ReadSignal(SqliteDataReader reader) => new()
    {
        WorkflowId = SqliteValueCodec.ToGuid(reader.GetString(0)),
        Sequence = reader.GetInt64(1),
        RunId = SqliteValueCodec.ToGuid(reader.GetString(2)),
        SignalId = SqliteValueCodec.ToGuid(reader.GetString(3)),
        WaitKey = reader.GetString(4),
        DedupeKey = reader.GetString(5),
        PayloadHash = (byte[])reader[6],
        Payload = (byte[])reader[7],
        Sender = reader.IsDBNull(8) ? null : reader.GetString(8),
        ReceivedAt = SqliteValueCodec.FromTicks(reader.GetInt64(9)),
        ExpiresAt = reader.IsDBNull(10) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(10)),
        ConsumedBy = reader.IsDBNull(11) ? null : SqliteValueCodec.ToGuid(reader.GetString(11)),
        Disposition = reader.IsDBNull(12) ? null : (SignalDisposition)reader.GetInt32(12),
        ConsumedAt = reader.IsDBNull(13) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(13)),
    };

    private static RunHold ReadHold(SqliteDataReader reader) => new()
    {
        WorkflowId = SqliteValueCodec.ToGuid(reader.GetString(0)),
        DecidingSlotId = SqliteValueCodec.ToGuid(reader.GetString(1)),
        SuccessorJobId = SqliteValueCodec.ToGuid(reader.GetString(2)),
        Reason = (HoldReason)reader.GetInt32(3),
        WaitKey = reader.IsDBNull(4) ? null : reader.GetString(4),
        ControlId = reader.IsDBNull(5) ? null : SqliteValueCodec.ToGuid(reader.GetString(5)),
        Deadline = reader.IsDBNull(6) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(6)),
        DecidedAt = SqliteValueCodec.FromTicks(reader.GetInt64(7)),
    };

    private static void RequireSignalKey(string key, string name)
    {
        if (string.IsNullOrEmpty(key) || key.Length > InboxSignal.MaxKeyLength)
        {
            throw new ArgumentException($"A signal {name} must be 1 to {InboxSignal.MaxKeyLength} characters; got {key?.Length ?? 0}.", name);
        }
    }

    private sealed record PostFacts(Guid Segment, bool Open, bool Live, StoredDedupe? Same, StoredDedupe? Taken, long PendingCount);

    private sealed record StoredDedupe(string WaitKey, byte[] PayloadHash, bool Present, bool Pending);

    private sealed record SlotFacts(bool WorkflowPresent, InboxSignal? Claim, bool TimedOut, RunHold? Hold, SlotLease? Lease);

    private sealed record SlotLease(Guid? WorkflowId, JobState State, int Attempt, DateTimeOffset? Expiry, bool CancelRequested);

    private sealed record DenyFacts(long? Sequence, Guid? ConsumedBy, SignalDisposition? Disposition, Guid? SlotWorkflowId, JobState? SlotState);
}
