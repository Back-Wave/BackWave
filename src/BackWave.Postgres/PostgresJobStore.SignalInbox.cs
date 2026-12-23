using System.Data.Common;
using System.Security.Cryptography;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

// Every post, decision, hold, and denial of a run takes the run's row in agent_inboxes first and holds it to the
// commit, never the workflows row that an append locks. A post names its run. A decision, a hold, and a denial
// name only the workflow, so they take the row of the workflow's run, which is the same row in every segment of
// the run. Instants are UTC ticks.
public sealed partial class PostgresJobStore : ISignalInboxStore
{
    private const string SignalColumns =
        "s.workflow_id, s.sequence, s.run_id, s.signal_id, s.wait_key, s.dedupe_key, s.payload_hash, s.payload, s.sender, "
        + "s.received_at, s.expires_at, s.consumed_by, s.disposition, s.consumed_at";

    private const string HoldColumns =
        "h.workflow_id, h.deciding_slot_id, h.successor_job_id, h.reason, h.wait_key, h.control_id, h.deadline, h.decided_at";

    // A $run value that casts to a uuid: the run id in "D" format.
    private const string RunIdPattern = "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$";

    // The run a workflow belongs to: the run id its $run index row names, or the workflow id when it has none.
    private static string RunOf(string workflowId) =>
        $"""
        COALESCE((SELECT a.value::uuid FROM backwave.agent_run_attributes a
                  WHERE a.workflow_id = {workflowId} AND a.key = '{RunAttribute.RunKey}' AND a.value ~ '{RunIdPattern}'
                  ORDER BY a.value
                  LIMIT 1), {workflowId})
        """;

    // A signal that has not expired at @now (UTC ticks), written as the pending index orders it.
    private static string PendingAt(string expiresAt) => $"COALESCE({expiresAt}, 9223372036854775807) > @now";

    // The first statement of every inbox op. The first take creates the row. Counting in takes, a column
    // outside the key, makes the upsert lock an existing row FOR NO KEY UPDATE.
    private static string TakeInbox(string runId) =>
        $"""
        INSERT INTO backwave.agent_inboxes AS i (run_id) VALUES ({runId})
        ON CONFLICT (run_id) DO UPDATE SET takes = i.takes + 1
        RETURNING takes;
        """;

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
        return InInboxTransactionAsync(
            transaction,
            (connection, inbox, hintQueues) => PostSignalCoreAsync(connection, inbox, signal, hash, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(SignalPostResult Result, bool Wrote)> PostSignalCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var facts = await TakeInboxAndReadPostAsync(connection, transaction, signal, now, cancellationToken).ConfigureAwait(false);
        var (result, wake) = DecidePost(facts, signal.WaitKey, hash, _options.Bounds.MaxPendingSignalsPerRun);
        if (wake)
        {
            await WakeWaitingSuccessorsAsync(connection, transaction, facts!.Segment, signal.WaitKey, now, hintQueues, cancellationToken)
                .ConfigureAwait(false);
        }
        if (result == SignalPostResult.Posted)
        {
            await StoreSignalAsync(
                connection, transaction, signal with { WorkflowId = facts!.Segment }, hash, now, replace: facts.Same is not null, cancellationToken)
                .ConfigureAwait(false);
        }
        return (result, result is SignalPostResult.Posted or SignalPostResult.AlreadyPresent);
    }

    // Under the run's inbox row, the post follows the continuations of the workflow it names to the run's current
    // segment, so a post that races a continue lands in the segment the continue wrote. The segment is read under
    // a key share lock held to the commit. A purge that deleted the row first leaves no row, so the post is
    // RunEnded; a later purge waits for the post, so the signal insert never meets a foreign-key error. The lock
    // does not conflict with the share lock of an append.
    private async ValueTask<PostFacts?> TakeInboxAndReadPostAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SignalPost signal, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            TakeInbox("@runId") +
            $"""
            SELECT w.workflow_id,
                   w.cancelled_at IS NULL,
                   EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id AND j.state IN (0, 1, 2)),
                   s.wait_key, s.payload_hash,
                   s.consumed_by IS NOT NULL OR s.expires_at IS NULL OR s.expires_at > @now,
                   s.consumed_by IS NULL AND (s.expires_at IS NULL OR s.expires_at > @now),
                   t.wait_key, t.payload_hash,
                   (SELECT count(*) FROM (
                       SELECT 1 FROM backwave.agent_signals p
                       WHERE p.run_id = @runId AND p.consumed_by IS NULL AND {PendingAt("p.expires_at")}
                       LIMIT @cap) pending)
            FROM {CurrentSegment} current
            JOIN backwave.workflows w ON w.workflow_id = current.workflow_id
            LEFT JOIN backwave.agent_signals s ON s.run_id = @runId AND s.dedupe_key = @dedupeKey
            LEFT JOIN backwave.agent_taken_keys t ON t.run_id = @runId AND t.dedupe_key = @dedupeKey
            FOR KEY SHARE OF w
            """,
            connection, transaction);
        command.Parameters.AddWithValue("runId", signal.RunId);
        command.Parameters.AddWithValue("workflowId", signal.WorkflowId);
        command.Parameters.AddWithValue("dedupeKey", signal.DedupeKey);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("cap", _options.Bounds.MaxPendingSignalsPerRun);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var same = reader.IsDBNull(3)
            ? null
            : new StoredDedupe(reader.GetString(3), reader.GetFieldValue<byte[]>(4), reader.GetBoolean(5), reader.GetBoolean(6));
        var taken = reader.IsDBNull(7)
            ? null
            : new StoredDedupe(reader.GetString(7), reader.GetFieldValue<byte[]>(8), Present: true, Pending: false);
        return new PostFacts(reader.GetGuid(0), reader.GetBoolean(1), reader.GetBoolean(2), same, taken, reader.GetInt64(9));
    }

    // In order: the run ended, the run has a present signal with the dedupe key or a slot of the run took the key,
    // or the run is at the cap. A repeat wakes again only while its signal is pending.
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

    // Moves the delayed successor of every wait hold of the workflow on the wait key to now, locking the job rows
    // in id order. A Scheduled successor is due now, so its queue gets a wake-up hint.
    private async ValueTask WakeWaitingSuccessorsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid workflowId, string waitKey, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            WITH waiting AS (
                SELECT j.job_id FROM backwave.agent_holds h
                JOIN backwave.jobs j ON j.job_id = h.successor_job_id
                WHERE h.workflow_id = @workflowId AND h.reason = 0 AND h.wait_key = @waitKey
                  AND j.state IN (0, 1) AND j.due_time > @now
                ORDER BY j.job_id
                FOR UPDATE OF j
            )
            UPDATE backwave.jobs j SET due_time = @now
            FROM waiting
            WHERE j.job_id = waiting.job_id
            RETURNING j.state, j.queue
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.AddWithValue("waitKey", waitKey);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if ((JobState)reader.GetInt32(0) == JobState.Scheduled)
            {
                hintQueues.Add(reader.GetString(1));
            }
        }
    }

    // A replaced signal expired before any slot took it, and the new one takes its dedupe key.
    private async ValueTask StoreSignalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        bool replace, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            (replace ? "DELETE FROM backwave.agent_signals WHERE run_id = @runId AND dedupe_key = @dedupeKey;\n" : "") +
            """
            INSERT INTO backwave.agent_signals
                (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, sender, received_at, expires_at)
            VALUES (@workflowId, @runId, @signalId, @waitKey, @dedupeKey, @hash, @payload, @sender, @receivedAt, @expiresAt)
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", signal.WorkflowId);
        command.Parameters.AddWithValue("runId", signal.RunId);
        command.Parameters.AddWithValue("signalId", signal.SignalId);
        command.Parameters.AddWithValue("waitKey", signal.WaitKey);
        command.Parameters.AddWithValue("dedupeKey", signal.DedupeKey);
        command.Parameters.AddWithValue("hash", hash);
        command.Parameters.AddWithValue("payload", signal.Payload.ToArray());
        command.Parameters.AddWithValue("sender", (object?)signal.Sender ?? DBNull.Value);
        command.Parameters.AddWithValue("receivedAt", now.UtcTicks);
        command.Parameters.AddWithValue("expiresAt", (object?)signal.ExpiresAt?.UtcTicks ?? DBNull.Value);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireSignalKey(request.WaitKey, nameof(WaitRequest.WaitKey));
        return InInboxTransactionAsync(
            transaction: null,
            (connection, inbox, hintQueues) => DecideCoreAsync(connection, inbox, request, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(WaitDecision Decision, bool Wrote)> DecideCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, WaitRequest request, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var slot = await TakeInboxAndReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken)
            .ConfigureAwait(false);
        if (EarlierOrEnded(slot, request.WorkflowId) is { } decided)
        {
            return (decided, false);
        }
        if (await ClaimSignalAsync(connection, transaction, request, now, cancellationToken).ConfigureAwait(false) is { } claimed)
        {
            return (new WaitDecision.Claimed(claimed), true);
        }
        if (request.Deadline is { } deadline && now >= deadline)
        {
            await using var timeout = Cmd(
                "INSERT INTO backwave.agent_timeouts (workflow_id, slot_id) VALUES (@workflowId, @slotId)", connection, transaction);
            timeout.Parameters.AddWithValue("workflowId", request.WorkflowId);
            timeout.Parameters.AddWithValue("slotId", request.SlotId);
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

    // The lowest-sequence pending signal on the wait key that was received by the deadline and has not expired,
    // claimed for the slot. The pending set is read whole, at most the cap, so the planner cannot walk the segment
    // in sequence order through its expired signals. The claim checks consumed_by again on the locked row, and
    // records the dedupe key under the run, where it outlives the segment that holds the signal.
    private async ValueTask<InboxSignal?> ClaimSignalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            WITH pending AS MATERIALIZED (
                SELECT sequence FROM backwave.agent_signals
                WHERE workflow_id = @workflowId AND wait_key = @waitKey AND consumed_by IS NULL
                  AND (@deadline::bigint IS NULL OR received_at <= @deadline::bigint)
                  AND {PendingAt("expires_at")}
            ),
            next AS (
                SELECT workflow_id AS w, sequence AS seq FROM backwave.agent_signals
                WHERE workflow_id = @workflowId AND sequence = (SELECT min(sequence) FROM pending)
                FOR UPDATE
            ),
            claimed AS (
                UPDATE backwave.agent_signals AS s SET consumed_by = @slotId, disposition = 0, consumed_at = @now
                FROM next
                WHERE s.workflow_id = next.w AND s.sequence = next.seq AND s.consumed_by IS NULL
                RETURNING s.*
            ),
            taken AS (
                INSERT INTO backwave.agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash)
                SELECT run_id, dedupe_key, wait_key, payload_hash FROM claimed
                ON CONFLICT (run_id, dedupe_key) DO UPDATE SET wait_key = EXCLUDED.wait_key, payload_hash = EXCLUDED.payload_hash
            )
            SELECT {SignalColumns} FROM claimed s
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", request.WorkflowId);
        command.Parameters.AddWithValue("waitKey", request.WaitKey);
        command.Parameters.AddWithValue("deadline", (object?)request.Deadline?.UtcTicks ?? DBNull.Value);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("slotId", request.SlotId);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSignal(reader) : null;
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
        return InInboxTransactionAsync(
            transaction,
            (connection, inbox, hintQueues) => HoldCoreAsync(connection, inbox, request, now, hintQueues, cancellationToken),
            cancellationToken);
    }

    // A new hold passes the slot's consumed claim and its timeout on to the successor, which does the slot's
    // work after the hold. A denied claim stays with the slot.
    private async ValueTask<(WaitDecision Decision, bool Wrote)> HoldCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ControlHoldRequest request, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var slot = await TakeInboxAndReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken)
            .ConfigureAwait(false);
        if (EarlierHoldOrEnded(slot, request.WorkflowId, (request.Attempt, now)) is { } decided)
        {
            return (decided, false);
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
            """
            UPDATE backwave.agent_signals SET consumed_by = @successorId
            WHERE workflow_id = @workflowId AND consumed_by = @slotId AND disposition = 0;
            UPDATE backwave.agent_timeouts SET slot_id = @successorId WHERE workflow_id = @workflowId AND slot_id = @slotId
            """,
            connection, transaction);
        pass.Parameters.AddWithValue("workflowId", request.WorkflowId);
        pass.Parameters.AddWithValue("slotId", request.SlotId);
        pass.Parameters.AddWithValue("successorId", request.Successor.JobId);
        await pass.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (held, true);
    }

    // Appends the successor through the Core append, whose share lock on the workflow row reads the cancel mark,
    // or moves the successor an earlier attempt of the slot appended to this workflow to its due time, unless it
    // ended. Then writes the hold.
    private async ValueTask<WaitDecision> WriteHoldAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, NewJob successor, RunHold hold, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var append = new WorkflowDefinition { WorkflowId = hold.WorkflowId, Members = [successor], IsAppend = true }
            .WithDistinctParents();
        var appended = await EnqueueWorkflowCoreAsync(connection, transaction, append, now, hintQueues, cancellationToken)
            .ConfigureAwait(false);
        switch (appended)
        {
            case WorkflowEnqueueResult.Ok:
                break;
            case WorkflowEnqueueResult.DuplicateMember:
                await using (var move = Cmd(
                    "UPDATE backwave.jobs SET due_time = @due WHERE job_id = @id AND workflow_id = @workflowId AND state IN (0, 1)",
                    connection, transaction))
                {
                    move.Parameters.AddWithValue("id", successor.JobId);
                    move.Parameters.AddWithValue("workflowId", hold.WorkflowId);
                    move.Parameters.AddWithValue("due", successor.DueTime.ToUniversalTime());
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
            INSERT INTO backwave.agent_holds
                (workflow_id, deciding_slot_id, successor_job_id, reason, wait_key, control_id, deadline, decided_at)
            VALUES (@workflowId, @slotId, @successorId, @reason, @waitKey, @controlId, @deadline, @decidedAt)
            """,
            connection, transaction);
        insert.Parameters.AddWithValue("workflowId", hold.WorkflowId);
        insert.Parameters.AddWithValue("slotId", hold.DecidingSlotId);
        insert.Parameters.AddWithValue("successorId", hold.SuccessorJobId);
        insert.Parameters.AddWithValue("reason", (int)hold.Reason);
        insert.Parameters.AddWithValue("waitKey", (object?)hold.WaitKey ?? DBNull.Value);
        insert.Parameters.AddWithValue("controlId", (object?)hold.ControlId ?? DBNull.Value);
        insert.Parameters.AddWithValue("deadline", (object?)hold.Deadline?.UtcTicks ?? DBNull.Value);
        insert.Parameters.AddWithValue("decidedAt", hold.DecidedAt.UtcTicks);
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return new WaitDecision.Held(hold);
    }

    // The slot's decision so far and its lease, read after the take of the inbox row of the workflow's run.
    private async ValueTask<SlotFacts> TakeInboxAndReadSlotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid workflowId, Guid slotId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            TakeInbox(RunOf("@workflowId")) +
            $"""
            SELECT EXISTS (SELECT 1 FROM backwave.workflows WHERE workflow_id = @workflowId),
                   EXISTS (SELECT 1 FROM backwave.agent_timeouts WHERE workflow_id = @workflowId AND slot_id = @slotId),
                   j.workflow_id, j.state, j.attempt, j.lease_expiry, j.cancel_requested
            FROM (SELECT 1) one
            LEFT JOIN backwave.jobs j ON j.job_id = @slotId;
            SELECT {SignalColumns} FROM backwave.agent_signals s
            WHERE s.workflow_id = @workflowId AND s.consumed_by = @slotId AND s.disposition = 0
            ORDER BY s.sequence
            LIMIT 1;
            SELECT {HoldColumns} FROM backwave.agent_holds h
            WHERE h.workflow_id = @workflowId AND h.deciding_slot_id = @slotId
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.AddWithValue("slotId", slotId);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var (workflowPresent, timedOut) = (reader.GetBoolean(0), reader.GetBoolean(1));
        var lease = reader.IsDBNull(3)
            ? null
            : new SlotLease(
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                (JobState)reader.GetInt32(3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetBoolean(6));
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var claim = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSignal(reader) : null;
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var hold = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadHold(reader) : null;
        return new SlotFacts(workflowPresent, claim, timedOut, hold, lease);
    }

    // The decision the slot made before, or why it cannot decide now. Null when it is live and undecided.
    private static WaitDecision? EarlierOrEnded(SlotFacts slot, Guid workflowId)
    {
        if (slot.Claim is { } claim)
        {
            return new WaitDecision.Claimed(claim);
        }
        return slot.TimedOut ? new WaitDecision.TimedOut() : EarlierHoldOrEnded(slot, workflowId);
    }

    // The hold the slot wrote before, or why it cannot hold now: the workflow is gone, the slot is not leased (by
    // the asking attempt, with its lease unexpired, when a holder asks), or it has a pending cancel. Null when it
    // is live and has not held, also when it claimed a signal or timed out before.
    private static WaitDecision? EarlierHoldOrEnded(SlotFacts slot, Guid workflowId, (int Attempt, DateTimeOffset Now)? holder = null)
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
        => InInboxTransactionAsync(
            transaction,
            (connection, inbox, _) => DenySignalCoreAsync(connection, inbox, workflowId, slotId, signalId, cancellationToken),
            cancellationToken);

    private async ValueTask<(SignalDenyResult Result, bool Wrote)> DenySignalCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid workflowId, Guid slotId, Guid signalId,
        CancellationToken cancellationToken)
    {
        DenyFacts facts;
        await using (var read = Cmd(
            TakeInbox(RunOf("@workflowId")) +
            """
            SELECT s.sequence, s.consumed_by, s.disposition, j.workflow_id, j.state
            FROM (SELECT 1) one
            LEFT JOIN LATERAL (
                SELECT sequence, consumed_by, disposition FROM backwave.agent_signals
                WHERE workflow_id = @workflowId AND signal_id = @signalId
                ORDER BY sequence
                LIMIT 1) s ON true
            LEFT JOIN backwave.jobs j ON j.job_id = @slotId
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("workflowId", workflowId);
            read.Parameters.AddWithValue("signalId", signalId);
            read.Parameters.AddWithValue("slotId", slotId);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            facts = new DenyFacts(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : (SignalDisposition)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : (JobState)reader.GetInt32(4));
        }
        if (Denial(facts, workflowId, slotId) is { } decided)
        {
            return (decided, false);
        }
        await using var deny = Cmd(
            "UPDATE backwave.agent_signals SET disposition = 1 WHERE workflow_id = @workflowId AND sequence = @sequence",
            connection, transaction);
        deny.Parameters.AddWithValue("workflowId", workflowId);
        deny.Parameters.AddWithValue("sequence", facts.Sequence!.Value);
        await deny.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (SignalDenyResult.Denied, true);
    }

    // What a denial returns without writing, in order: the slot denied the signal before, the slot is not leased,
    // or the signal is not its consumed claim. Null when it denies the slot's consumed claim.
    private static SignalDenyResult? Denial(DenyFacts facts, Guid workflowId, Guid slotId)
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
        return InInboxTransactionAsync(
            transaction,
            (connection, inbox, _) => ExpireSignalsCoreAsync(connection, inbox, runId, waitKey, throughSequence, now, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(int Result, bool Wrote)> ExpireSignalsCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, string waitKey, long throughSequence,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            TakeInbox("@runId") +
            $"""
            WITH expired AS (
                UPDATE backwave.agent_signals SET expires_at = @now
                WHERE run_id = @runId AND consumed_by IS NULL AND {PendingAt("expires_at")}
                  AND wait_key = @waitKey AND sequence <= @through
                RETURNING 1)
            SELECT count(*)::int FROM expired
            """,
            connection, transaction);
        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.AddWithValue("waitKey", waitKey);
        command.Parameters.AddWithValue("through", throughSequence);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var expired = reader.GetInt32(0);
        return (expired, expired > 0);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
    {
        RequireSignalKey(waitKey, nameof(waitKey));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.run_id = @runId AND s.wait_key = @waitKey ORDER BY s.sequence",
            connection);
        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.AddWithValue("waitKey", waitKey);
        return await ReadAllAsync(command, ReadSignal, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT {HoldColumns} FROM backwave.agent_holds h
            JOIN backwave.jobs j ON j.job_id = h.successor_job_id
            WHERE h.control_id = @controlId AND (@after::uuid IS NULL OR h.deciding_slot_id > @after::uuid)
              AND j.state IN (0, 1) AND j.due_time > @now
            ORDER BY h.deciding_slot_id
            LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("controlId", controlId);
        command.Parameters.AddWithValue("after", (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("limit", Math.Min(limit, _options.Bounds.MaxMonitorPageSize));
        return await ReadAllAsync(command, ReadHold, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.workflow_id = @workflowId ORDER BY s.sequence",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        return await ReadAllAsync(command, ReadSignal, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {HoldColumns} FROM backwave.agent_holds h WHERE h.workflow_id = @workflowId ORDER BY h.sequence",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        return await ReadAllAsync(command, ReadHold, cancellationToken).ConfigureAwait(false);
    }

    // Runs one inbox op in the caller's transaction, or in one of its own that commits only when the op wrote.
    // The wake-up hints of the queues whose successor the op made due go out with the commit.
    private async ValueTask<T> InInboxTransactionAsync<T>(
        DbTransaction? transaction,
        Func<NpgsqlConnection, NpgsqlTransaction, HashSet<string>, ValueTask<(T Result, bool Wrote)>> op,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var hintQueues = new HashSet<string>(StringComparer.Ordinal);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            var (enlisted, _) = await op(callerConnection, callerTransaction, hintQueues).ConfigureAwait(false);
            foreach (var queue in hintQueues)
            {
                await PublishHintAsync(callerConnection, callerTransaction, queue, cancellationToken).ConfigureAwait(false);
            }
            return enlisted;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (result, wrote) = await op(connection, ownTransaction, hintQueues).ConfigureAwait(false);
        if (!wrote)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _postCommitHints.Request(queue);
        }
        return result;
    }

    private static async ValueTask<IReadOnlyList<T>> ReadAllAsync<T>(
        NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }
        return rows;
    }

    private static InboxSignal ReadSignal(NpgsqlDataReader reader) => new()
    {
        WorkflowId = reader.GetGuid(0),
        Sequence = reader.GetInt64(1),
        RunId = reader.GetGuid(2),
        SignalId = reader.GetGuid(3),
        WaitKey = reader.GetString(4),
        DedupeKey = reader.GetString(5),
        PayloadHash = reader.GetFieldValue<byte[]>(6),
        Payload = reader.GetFieldValue<byte[]>(7),
        Sender = reader.IsDBNull(8) ? null : reader.GetString(8),
        ReceivedAt = Instant(reader.GetInt64(9)),
        ExpiresAt = reader.IsDBNull(10) ? null : Instant(reader.GetInt64(10)),
        ConsumedBy = reader.IsDBNull(11) ? null : reader.GetGuid(11),
        Disposition = reader.IsDBNull(12) ? null : (SignalDisposition)reader.GetInt32(12),
        ConsumedAt = reader.IsDBNull(13) ? null : Instant(reader.GetInt64(13)),
    };

    private static RunHold ReadHold(NpgsqlDataReader reader) => new()
    {
        WorkflowId = reader.GetGuid(0),
        DecidingSlotId = reader.GetGuid(1),
        SuccessorJobId = reader.GetGuid(2),
        Reason = (HoldReason)reader.GetInt32(3),
        WaitKey = reader.IsDBNull(4) ? null : reader.GetString(4),
        ControlId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
        Deadline = reader.IsDBNull(6) ? null : Instant(reader.GetInt64(6)),
        DecidedAt = Instant(reader.GetInt64(7)),
    };

    private static DateTimeOffset Instant(long utcTicks) => new(utcTicks, TimeSpan.Zero);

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
