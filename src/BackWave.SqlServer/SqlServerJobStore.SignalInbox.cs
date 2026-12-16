using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// Every post, decision, hold, denial, and expiry of a run takes the run's row in agent_inboxes first and holds it to
// the commit, never the workflows row that an append locks. A post names its run. A decision, a hold, and a denial
// name only the workflow, so they take the row of the workflow's run, which is the same row in every segment of the
// run. A post reads with plain reads, which READ_COMMITTED_SNAPSHOT serves without a lock, so it holds nothing on
// its segment: its uncommitted signal row is its only tie to the workflows row, and a delete of that row waits for
// it. A woken successor is due now, and a worker finds it at its next poll: SQL Server sends no wake-up hint.
// Instants are UTC ticks.
public sealed partial class SqlServerJobStore : ISignalInboxStore
{
    private const string SignalColumns =
        "s.workflow_id, s.[sequence], s.run_id, s.signal_id, s.wait_key, s.dedupe_key, s.payload_hash, s.payload, s.sender, "
        + "s.received_at, s.expires_at, s.consumed_by, s.disposition, s.consumed_at";

    private const string HoldColumns =
        "h.workflow_id, h.deciding_slot_id, h.successor_job_id, h.reason, h.wait_key, h.control_id, h.deadline, h.decided_at";

    /// <inheritdoc/>
    public ValueTask<SignalPostResult> PostSignalAsync(
        SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        RequireSignalKey(signal.WaitKey, nameof(SignalPost.WaitKey));
        RequireSignalKey(signal.DedupeKey, nameof(SignalPost.DedupeKey));
        if (signal.Payload.Length > options.Bounds.MaxSignalPayloadBytes)
        {
            throw new ArgumentException(
                $"A signal payload is {signal.Payload.Length} bytes, more than the MaxSignalPayloadBytes bound of {options.Bounds.MaxSignalPayloadBytes}.",
                nameof(signal));
        }
        var hash = SHA256.HashData(signal.Payload.Span);
        return InWriteTransactionAsync(
            transaction, "inbox_write",
            (connection, inbox) => PostSignalCoreAsync(connection, inbox, signal, hash, now, cancellationToken),
            cancellationToken, InboxTake("@runId", "runId", signal.RunId, cancellationToken));
    }

    private async ValueTask<(SignalPostResult Result, bool Keep)> PostSignalCoreAsync(
        SqlConnection connection, SqlTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var facts = await ReadPostAsync(connection, transaction, signal, now, cancellationToken).ConfigureAwait(false);
        var (result, wake) = DecidePost(facts, signal.WaitKey, hash, options.Bounds.MaxPendingSignalsPerRun);
        if (wake)
        {
            await WakeWaitingSuccessorsAsync(connection, transaction, facts!.Segment, signal.WaitKey, now, cancellationToken)
                .ConfigureAwait(false);
        }
        if (result == SignalPostResult.Posted)
        {
            await FailpointAsync("signal-post", cancellationToken).ConfigureAwait(false);
            if (!await StoreSignalAsync(
                    connection, transaction, signal with { WorkflowId = facts!.Segment }, hash, now, replace: facts.Same is not null,
                    cancellationToken).ConfigureAwait(false))
            {
                return (SignalPostResult.RunEnded, false);
            }
        }
        return (result, result is SignalPostResult.Posted or SignalPostResult.AlreadyPresent);
    }

    // Under the run's inbox row, the post follows the continuations of the workflow it names to the run's current
    // segment, so a post that races a continue lands in the segment the continue wrote.
    private async ValueTask<PostFacts?> ReadPostAsync(
        SqlConnection connection, SqlTransaction transaction, SignalPost signal, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            DECLARE @segment uniqueidentifier;
            {CurrentSegment("@workflowId", "@segment")}
            SELECT w.workflow_id,
                   CASE WHEN w.cancelled_at IS NULL THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id AND j.state IN (0, 1, 2))
                        THEN 1 ELSE 0 END,
                   s.wait_key, s.payload_hash,
                   CASE WHEN s.consumed_by IS NOT NULL OR s.live_until > @now THEN 1 ELSE 0 END,
                   CASE WHEN s.consumed_by IS NULL AND s.live_until > @now THEN 1 ELSE 0 END,
                   t.wait_key, t.payload_hash,
                   (SELECT COUNT(*) FROM (
                       SELECT TOP (@cap) p.[sequence] FROM backwave.agent_signals p
                       WHERE p.run_id = @runId AND p.consumed_by IS NULL AND p.live_until > @now) pending)
            FROM backwave.workflows w
            LEFT JOIN backwave.agent_signals s ON s.run_id = @runId AND {SameText("s.dedupe_key", "@dedupeKey")}
            LEFT JOIN backwave.agent_taken_keys t ON t.run_id = @runId AND {SameText("t.dedupe_key", "@dedupeKey")}
            WHERE w.workflow_id = @segment;
            """,
            connection, transaction);
        command.Parameters.AddWithValue("runId", signal.RunId);
        command.Parameters.AddWithValue("workflowId", signal.WorkflowId);
        command.Parameters.Add(SignalKey("dedupeKey", signal.DedupeKey));
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("cap", options.Bounds.MaxPendingSignalsPerRun);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var same = reader.IsDBNull(3)
            ? null
            : new StoredDedupe(reader.GetString(3), reader.GetFieldValue<byte[]>(4), reader.GetInt32(5) == 1, reader.GetInt32(6) == 1);
        var taken = reader.IsDBNull(7)
            ? null
            : new StoredDedupe(reader.GetString(7), reader.GetFieldValue<byte[]>(8), Present: true, Pending: false);
        return new PostFacts(reader.GetGuid(0), reader.GetInt32(1) == 1, reader.GetInt32(2) == 1, same, taken, reader.GetInt32(9));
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

    // Moves the delayed successor of every wait hold of the workflow on the wait key to now, one job row per
    // statement in job id order.
    private async ValueTask WakeWaitingSuccessorsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, string waitKey, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = new List<Guid>();
        await using (var find = Cmd(
            $"""
            SELECT j.job_id FROM backwave.agent_holds h
            JOIN backwave.jobs j ON j.job_id = h.successor_job_id
            WHERE h.workflow_id = @workflowId AND h.reason = 0 AND {SameText("h.wait_key", "@waitKey")}
              AND j.state IN (0, 1) AND j.due_time > @now
            """,
            connection, transaction))
        {
            find.Parameters.AddWithValue("workflowId", workflowId);
            find.Parameters.Add(SignalKey("waitKey", waitKey));
            find.Parameters.AddWithValue("now", now);
            await using var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                waiting.Add(reader.GetGuid(0));
            }
        }
        waiting.Sort();

        foreach (var jobId in waiting)
        {
            await using var move = Cmd(
                "UPDATE backwave.jobs SET due_time = @now WHERE job_id = @id AND state IN (0, 1) AND due_time > @now",
                connection, transaction);
            move.Parameters.AddWithValue("now", now);
            move.Parameters.AddWithValue("id", jobId);
            await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // A replaced signal expired before any slot took it, and the new one takes its dedupe key. False when the segment
    // is gone by the insert (547): a node on an older schema version purged it after the post read it. The post then
    // keeps nothing, so its rollback takes the delete back too.
    private async ValueTask<bool> StoreSignalAsync(
        SqlConnection connection, SqlTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        bool replace, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            (replace ? $"DELETE FROM backwave.agent_signals WHERE run_id = @runId AND {SameText("dedupe_key", "@dedupeKey")};\n" : "")
            + """
              INSERT INTO backwave.agent_signals
                  (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, sender, received_at, expires_at)
              VALUES (@workflowId, @runId, @signalId, @waitKey, @dedupeKey, @hash, @payload, @sender, @receivedAt, @expiresAt);
              """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", signal.WorkflowId);
        command.Parameters.AddWithValue("runId", signal.RunId);
        command.Parameters.AddWithValue("signalId", signal.SignalId);
        command.Parameters.Add(SignalKey("waitKey", signal.WaitKey));
        command.Parameters.Add(SignalKey("dedupeKey", signal.DedupeKey));
        command.Parameters.Add("hash", SqlDbType.Binary, hash.Length).Value = hash;
        command.Parameters.Add("payload", SqlDbType.VarBinary, -1).Value = signal.Payload.ToArray();
        command.Parameters.Add("sender", SqlDbType.NVarChar, -1).Value = (object?)signal.Sender ?? DBNull.Value;
        command.Parameters.AddWithValue("receivedAt", now.UtcTicks);
        command.Parameters.Add(Ticks("expiresAt", signal.ExpiresAt));
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqlException exception) when (IsMissingParent(exception))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireSignalKey(request.WaitKey, nameof(WaitRequest.WaitKey));
        return InWriteTransactionAsync(
            transaction: null, "inbox_write",
            (connection, inbox) => DecideCoreAsync(connection, inbox, request, now, cancellationToken),
            cancellationToken, InboxTake(RunOf("@workflowId"), "workflowId", request.WorkflowId, cancellationToken));
    }

    private async ValueTask<(WaitDecision Decision, bool Keep)> DecideCoreAsync(
        SqlConnection connection, SqlTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var slot = await ReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken)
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
            try
            {
                await timeout.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException exception) when (IsMissingParent(exception))
            {
                return (new WaitDecision.RunEnded(), false);
            }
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
            now, cancellationToken).ConfigureAwait(false);
        return (held, held is WaitDecision.Held);
    }

    // The lowest-sequence pending signal on the wait key that was received by the deadline and has not expired,
    // claimed for the slot. The UPDATE checks consumed_by and the expiry again on the row it locks. The claim records
    // the dedupe key under the run, where it outlives the segment that holds the signal; only a claim writes a taken
    // key, and every claim of the run holds its inbox row, so the update-then-insert has no racing insert.
    private async ValueTask<InboxSignal?> ClaimSignalAsync(
        SqlConnection connection, SqlTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var claim = Cmd(
            $"""
            DECLARE @claimed TABLE ([sequence] bigint NOT NULL);
            UPDATE s SET consumed_by = @slotId, disposition = 0, consumed_at = @now
            OUTPUT inserted.[sequence] INTO @claimed ([sequence])
            FROM backwave.agent_signals s
            WHERE s.workflow_id = @workflowId AND s.consumed_by IS NULL AND s.live_until > @now
              AND s.[sequence] = (
                  SELECT MIN(p.[sequence]) FROM backwave.agent_signals p
                  WHERE p.workflow_id = @workflowId AND {SameText("p.wait_key", "@waitKey")} AND p.consumed_by IS NULL
                    AND (@deadline IS NULL OR p.received_at <= @deadline) AND p.live_until > @now);
            IF @@ROWCOUNT = 1
            BEGIN
                UPDATE t SET wait_key = s.wait_key, payload_hash = s.payload_hash
                FROM backwave.agent_taken_keys t
                JOIN backwave.agent_signals s ON s.run_id = t.run_id AND {SameText("s.dedupe_key", "t.dedupe_key")}
                WHERE s.workflow_id = @workflowId AND s.[sequence] = (SELECT [sequence] FROM @claimed);
                IF @@ROWCOUNT = 0
                    INSERT INTO backwave.agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash)
                    SELECT run_id, dedupe_key, wait_key, payload_hash FROM backwave.agent_signals
                    WHERE workflow_id = @workflowId AND [sequence] = (SELECT [sequence] FROM @claimed);
            END;
            SELECT {SignalColumns} FROM backwave.agent_signals s
            WHERE s.workflow_id = @workflowId AND s.[sequence] = (SELECT [sequence] FROM @claimed);
            """,
            connection, transaction);
        claim.Parameters.AddWithValue("slotId", request.SlotId);
        claim.Parameters.AddWithValue("now", now.UtcTicks);
        claim.Parameters.AddWithValue("workflowId", request.WorkflowId);
        claim.Parameters.Add(SignalKey("waitKey", request.WaitKey));
        claim.Parameters.Add(Ticks("deadline", request.Deadline));
        await using var reader = await claim.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false) ? ReadSignal(reader) : null;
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
            transaction, "inbox_write",
            (connection, inbox) => HoldCoreAsync(connection, inbox, request, now, cancellationToken),
            cancellationToken, InboxTake(RunOf("@workflowId"), "workflowId", request.WorkflowId, cancellationToken));
    }

    // A new hold passes the slot's consumed claim and its timeout on to the successor, which does the slot's
    // work after the hold. A denied claim stays with the slot.
    private async ValueTask<(WaitDecision Decision, bool Keep)> HoldCoreAsync(
        SqlConnection connection, SqlTransaction transaction, ControlHoldRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var slot = await ReadSlotAsync(connection, transaction, request.WorkflowId, request.SlotId, cancellationToken)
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
            now, cancellationToken).ConfigureAwait(false);
        if (held is not WaitDecision.Held)
        {
            return (held, false);
        }
        await using var pass = Cmd(
            """
            UPDATE backwave.agent_signals SET consumed_by = @successorId
            WHERE workflow_id = @workflowId AND consumed_by = @slotId AND disposition = 0;
            UPDATE backwave.agent_timeouts SET slot_id = @successorId WHERE workflow_id = @workflowId AND slot_id = @slotId;
            """,
            connection, transaction);
        pass.Parameters.AddWithValue("successorId", request.Successor.JobId);
        pass.Parameters.AddWithValue("workflowId", request.WorkflowId);
        pass.Parameters.AddWithValue("slotId", request.SlotId);
        await pass.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (held, true);
    }

    // Appends the successor through the Core append, whose shared lock on the workflow row reads the cancel mark and
    // holds the row to the commit, or moves the successor an earlier attempt of the slot appended to this workflow to
    // its due time, unless it ended. Then writes the hold.
    private async ValueTask<WaitDecision> WriteHoldAsync(
        SqlConnection connection, SqlTransaction transaction, NewJob successor, RunHold hold, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var append = new WorkflowDefinition { WorkflowId = hold.WorkflowId, Members = [successor], IsAppend = true }
            .WithDistinctParents();
        var appended = await EnqueueWorkflowCoreAsync(connection, transaction, append, now, cancellationToken).ConfigureAwait(false);
        switch (appended)
        {
            case WorkflowEnqueueResult.Ok:
                break;
            case WorkflowEnqueueResult.DuplicateMember:
                await using (var move = Cmd(
                    "UPDATE backwave.jobs SET due_time = @due WHERE job_id = @id AND workflow_id = @workflowId AND state IN (0, 1)",
                    connection, transaction))
                {
                    move.Parameters.AddWithValue("due", successor.DueTime);
                    move.Parameters.AddWithValue("id", successor.JobId);
                    move.Parameters.AddWithValue("workflowId", hold.WorkflowId);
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
        insert.Parameters.Add(SignalKey("waitKey", hold.WaitKey));
        insert.Parameters.Add("controlId", SqlDbType.UniqueIdentifier).Value = (object?)hold.ControlId ?? DBNull.Value;
        insert.Parameters.Add(Ticks("deadline", hold.Deadline));
        insert.Parameters.AddWithValue("decidedAt", hold.DecidedAt.UtcTicks);
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return new WaitDecision.Held(hold);
    }

    // The slot's decision so far and its lease, read after the take of the inbox row of the workflow's run. A slot
    // holds at most one consumed claim, and the lowest sequence reads first.
    private async ValueTask<SlotFacts> ReadSlotAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, Guid slotId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            SELECT TOP (1)
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.workflows WHERE workflow_id = @workflowId) THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.agent_timeouts WHERE workflow_id = @workflowId AND slot_id = @slotId)
                        THEN 1 ELSE 0 END,
                   j.workflow_id, j.state, j.attempt, j.lease_expiry, j.cancel_requested,
                   {SignalColumns},
                   {HoldColumns}
            FROM (VALUES (1)) AS one (x)
            LEFT JOIN backwave.jobs j ON j.job_id = @slotId
            LEFT JOIN backwave.agent_signals s ON s.workflow_id = @workflowId AND s.consumed_by = @slotId AND s.disposition = 0
            LEFT JOIN backwave.agent_holds h ON h.workflow_id = @workflowId AND h.deciding_slot_id = @slotId
            ORDER BY s.[sequence]
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.AddWithValue("slotId", slotId);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
        var lease = reader.IsDBNull(3)
            ? null
            : new SlotLease(
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                ReadState(reader, 3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetBoolean(6));
        const int claimAt = 7;
        const int holdAt = claimAt + 14;
        return new SlotFacts(
            reader.GetInt32(0) == 1,
            reader.IsDBNull(claimAt) ? null : ReadSignal(reader, claimAt),
            reader.GetInt32(1) == 1,
            reader.IsDBNull(holdAt) ? null : ReadHold(reader, holdAt),
            lease);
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
        => InWriteTransactionAsync(
            transaction, "inbox_write",
            (connection, inbox) => DenySignalCoreAsync(connection, inbox, workflowId, slotId, signalId, cancellationToken),
            cancellationToken, InboxTake(RunOf("@workflowId"), "workflowId", workflowId, cancellationToken));

    private async ValueTask<(SignalDenyResult Result, bool Keep)> DenySignalCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, Guid slotId, Guid signalId,
        CancellationToken cancellationToken)
    {
        DenyFacts facts;
        await using (var read = Cmd(
            """
            SELECT s.[sequence], s.consumed_by, s.disposition, j.workflow_id, j.state
            FROM (VALUES (1)) AS one (x)
            OUTER APPLY (
                SELECT TOP (1) [sequence], consumed_by, disposition FROM backwave.agent_signals
                WHERE workflow_id = @workflowId AND signal_id = @signalId
                ORDER BY [sequence]) s
            LEFT JOIN backwave.jobs j ON j.job_id = @slotId
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("workflowId", workflowId);
            read.Parameters.AddWithValue("signalId", signalId);
            read.Parameters.AddWithValue("slotId", slotId);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
            facts = new DenyFacts(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : (SignalDisposition)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : ReadState(reader, 4));
        }
        if (Denial(facts, workflowId, slotId) is { } decided)
        {
            return (decided, false);
        }
        await using var deny = Cmd(
            "UPDATE backwave.agent_signals SET disposition = 1 WHERE workflow_id = @workflowId AND [sequence] = @sequence",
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
        return InWriteTransactionAsync(
            transaction, "inbox_write",
            (connection, inbox) => ExpireSignalsCoreAsync(connection, inbox, runId, waitKey, throughSequence, now, cancellationToken),
            cancellationToken, InboxTake("@runId", "runId", runId, cancellationToken));
    }

    private async ValueTask<(int Result, bool Keep)> ExpireSignalsCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid runId, string waitKey, long throughSequence,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            UPDATE backwave.agent_signals SET expires_at = @now
            WHERE run_id = @runId AND consumed_by IS NULL AND live_until > @now
              AND {SameText("wait_key", "@waitKey")} AND [sequence] <= @through
            """,
            connection, transaction);
        command.Parameters.AddWithValue("now", now.UtcTicks);
        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.Add(SignalKey("waitKey", waitKey));
        command.Parameters.AddWithValue("through", throughSequence);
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
            $"""
            SELECT {SignalColumns} FROM backwave.agent_signals s
            WHERE s.run_id = @runId AND {SameText("s.wait_key", "@waitKey")}
            ORDER BY s.[sequence]
            """,
            connection);
        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.Add(SignalKey("waitKey", waitKey));
        return await ReadSignalsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        var take = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The page is in SQL Server's order of uniqueidentifier, which the comparison with @after follows too.
        await using var command = Cmd(
            $"""
            SELECT TOP (@take) {HoldColumns} FROM backwave.agent_holds h
            JOIN backwave.jobs j ON j.job_id = h.successor_job_id
            WHERE h.control_id = @controlId{(after is null ? "" : " AND h.deciding_slot_id > @after")}
              AND j.state IN (0, 1) AND j.due_time > @now
            ORDER BY h.deciding_slot_id
            """,
            connection);
        command.Parameters.AddWithValue("controlId", controlId);
        if (after is { } afterId)
        {
            command.Parameters.AddWithValue("after", afterId);
        }
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("take", take);
        return await ReadHoldsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.workflow_id = @workflowId ORDER BY s.[sequence]",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        return await ReadSignalsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {HoldColumns} FROM backwave.agent_holds h WHERE h.workflow_id = @workflowId ORDER BY h.[sequence]",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        return await ReadHoldsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<IReadOnlyList<InboxSignal>> ReadSignalsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var signals = new List<InboxSignal>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            signals.Add(ReadSignal(reader));
        }
        return signals;
    }

    private static async ValueTask<IReadOnlyList<RunHold>> ReadHoldsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var holds = new List<RunHold>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            holds.Add(ReadHold(reader));
        }
        return holds;
    }

    private static InboxSignal ReadSignal(SqlDataReader reader, int at = 0) => new()
    {
        WorkflowId = reader.GetGuid(at),
        Sequence = reader.GetInt64(at + 1),
        RunId = reader.GetGuid(at + 2),
        SignalId = reader.GetGuid(at + 3),
        WaitKey = reader.GetString(at + 4),
        DedupeKey = reader.GetString(at + 5),
        PayloadHash = reader.GetFieldValue<byte[]>(at + 6),
        Payload = reader.GetFieldValue<byte[]>(at + 7),
        Sender = reader.IsDBNull(at + 8) ? null : reader.GetString(at + 8),
        ReceivedAt = Instant(reader.GetInt64(at + 9)),
        ExpiresAt = reader.IsDBNull(at + 10) ? null : Instant(reader.GetInt64(at + 10)),
        ConsumedBy = reader.IsDBNull(at + 11) ? null : reader.GetGuid(at + 11),
        Disposition = reader.IsDBNull(at + 12) ? null : (SignalDisposition)reader.GetInt32(at + 12),
        ConsumedAt = reader.IsDBNull(at + 13) ? null : Instant(reader.GetInt64(at + 13)),
    };

    private static RunHold ReadHold(SqlDataReader reader, int at = 0) => new()
    {
        WorkflowId = reader.GetGuid(at),
        DecidingSlotId = reader.GetGuid(at + 1),
        SuccessorJobId = reader.GetGuid(at + 2),
        Reason = (HoldReason)reader.GetInt32(at + 3),
        WaitKey = reader.IsDBNull(at + 4) ? null : reader.GetString(at + 4),
        ControlId = reader.IsDBNull(at + 5) ? null : reader.GetGuid(at + 5),
        Deadline = reader.IsDBNull(at + 6) ? null : Instant(reader.GetInt64(at + 6)),
        DecidedAt = Instant(reader.GetInt64(at + 7)),
    };

    private static void RequireSignalKey(string key, string name)
    {
        if (string.IsNullOrEmpty(key) || key.Length > InboxSignal.MaxKeyLength)
        {
            throw new ArgumentException($"A signal {name} must be 1 to {InboxSignal.MaxKeyLength} characters; got {key?.Length ?? 0}.", name);
        }
    }

    // Sized to the key columns, so every call of a statement shares one plan.
    private static SqlParameter SignalKey(string name, string? key)
        => new(name, SqlDbType.NVarChar, InboxSignal.MaxKeyLength) { Value = (object?)key ?? DBNull.Value };

    private static SqlParameter Ticks(string name, DateTimeOffset? instant)
        => new(name, SqlDbType.BigInt) { Value = (object?)instant?.UtcTicks ?? DBNull.Value };

    private sealed record PostFacts(Guid Segment, bool Open, bool Live, StoredDedupe? Same, StoredDedupe? Taken, long PendingCount);

    private sealed record StoredDedupe(string WaitKey, byte[] PayloadHash, bool Present, bool Pending);

    private sealed record SlotFacts(bool WorkflowPresent, InboxSignal? Claim, bool TimedOut, RunHold? Hold, SlotLease? Lease);

    private sealed record SlotLease(Guid? WorkflowId, JobState State, int Attempt, DateTimeOffset? Expiry, bool CancelRequested);

    private sealed record DenyFacts(long? Sequence, Guid? ConsumedBy, SignalDisposition? Disposition, Guid? SlotWorkflowId, JobState? SlotState);
}
