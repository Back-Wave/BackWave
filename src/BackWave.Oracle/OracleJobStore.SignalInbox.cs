using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Oracle;

// Every post, decision, hold, denial, and expiry of a run takes the run's row in agent_inboxes FOR UPDATE first
// and holds it to the commit, never the workflows row that an append locks. Oracle has no shared row lock, so a
// post that locked the workflows row would make every append to the segment wait for it. A post names its run.
// A decision, a hold, and a denial name only the workflow, so they take the row of the workflow's run, which is
// the same row in every segment of the run. A post reads its segment without a lock: the foreign key of its
// signal insert is its only tie to the workflows row, and a delete of that row waits for the insert to commit.
// Instants are UTC ticks.
public sealed partial class OracleJobStore : ISignalInboxStore
{
    private const string SignalColumns =
        "s.workflow_id, s.sequence, s.run_id, s.signal_id, s.wait_key, s.dedupe_key, s.payload_hash, s.payload, s.sender, "
        + "s.received_at, s.expires_at, s.consumed_by, s.disposition, s.consumed_at";

    private const string HoldColumns =
        "h.workflow_id, h.deciding_slot_id, h.successor_job_id, h.reason, h.wait_key, h.control_id, h.deadline, h.decided_at";

    // The run a workflow belongs to: the run id its $run index row names, or the workflow id when it has none. The
    // store parses the run id when it writes the row, so the query never converts text to RAW.
    private static string RunOf(string workflowId) =>
        $"""
        NVL((SELECT MIN(a.run_id) KEEP (DENSE_RANK FIRST ORDER BY a.value) FROM backwave.agent_run_attributes a
             WHERE a.workflow_id = {workflowId} AND a.key = '{RunAttribute.RunKey}' AND a.run_id IS NOT NULL), {workflowId})
        """;

    // The run's current segment from a workflow on: the end of its chain of continuations. A segment continues
    // once, so the chain has one leaf.
    private static string CurrentSegment(string workflowId) =>
        $"""
        NVL((SELECT c.continued_in FROM backwave.agent_run_continuations c
             WHERE CONNECT_BY_ISLEAF = 1
             START WITH c.workflow_id = {workflowId}
             CONNECT BY c.workflow_id = PRIOR c.continued_in), {workflowId})
        """;

    // A signal that has not expired at :now (UTC ticks), written exactly as the pending indexes spell it.
    private static string PendingAt(string expiresAt) => $"NVL({expiresAt}, 9223372036854775807) > :now";

    // The first statement of every inbox op: lock the row of the run that `run` names to the commit, and hand the
    // run back in :taken. A run's first take creates the row in an autonomous transaction that commits at once, so
    // the row is in every other session's view before any session holds it. The retention sweep relies on that: it
    // deletes a segment only when it holds the run's row or sees none, so a row it could not see would let it
    // delete the segment under an open post and wait for the post's signal insert. A take that loses a new row to
    // the sweep before it locks it creates the row again. Only a serializable caller transaction, which never sees
    // a row committed after it began, runs out of attempts.
    private static string TakeInbox(string run) =>
        $"""
        DECLARE
            target RAW(16);
            held RAW(16);
            PROCEDURE create_inbox(id RAW) IS
                PRAGMA AUTONOMOUS_TRANSACTION;
            BEGIN
                INSERT INTO backwave.agent_inboxes (run_id) VALUES (id);
                COMMIT;
            EXCEPTION
                WHEN DUP_VAL_ON_INDEX THEN
                    ROLLBACK;
            END;
        BEGIN
            SELECT {run} INTO target FROM dual;
            FOR attempt IN 1 .. 5 LOOP
                BEGIN
                    SELECT run_id INTO held FROM backwave.agent_inboxes WHERE run_id = target FOR UPDATE;
                    :taken := target;
                    RETURN;
                EXCEPTION
                    WHEN NO_DATA_FOUND THEN
                        create_inbox(target);
                END;
            END LOOP;
            RAISE_APPLICATION_ERROR(-20017,
                'The inbox row of run ' || RAWTOHEX(target) || ' cannot be locked. A signal inbox call needs a READ COMMITTED transaction.');
        END;
        """;

    // Locks the inbox row of the run that `run` names, an expression over the one bind `parameter`.
    private async ValueTask<Guid> TakeInboxAsync(
        OracleConnection connection, OracleTransaction transaction, string run, OracleParameter parameter,
        CancellationToken cancellationToken)
    {
        var taken = new OracleParameter("taken", OracleDbType.Raw, 16) { Direction = ParameterDirection.Output };
        await using var command = Cmd(TakeInbox(run), connection, transaction);
        command.Parameters.Add(parameter);
        command.Parameters.Add(taken);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return new Guid(((OracleBinary)taken.Value).Value);
    }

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
        return InInboxTransactionAsync(
            transaction,
            (connection, inbox) => PostSignalCoreAsync(connection, inbox, signal, hash, now, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(SignalPostResult Result, bool Wrote)> PostSignalCoreAsync(
        OracleConnection connection, OracleTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await TakeInboxAsync(connection, transaction, ":runId", Raw("runId", signal.RunId), cancellationToken).ConfigureAwait(false);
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
    // segment, so a post that races a continue lands in the segment the continue wrote. The segment row is read
    // without a lock.
    private async ValueTask<PostFacts?> ReadPostAsync(
        OracleConnection connection, OracleTransaction transaction, SignalPost signal, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            SELECT w.workflow_id,
                   CASE WHEN w.cancelled_at IS NULL THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id AND j.state IN (0, 1, 2))
                        THEN 1 ELSE 0 END,
                   s.wait_key, s.payload_hash,
                   CASE WHEN s.consumed_by IS NOT NULL OR {PendingAt("s.expires_at")} THEN 1 ELSE 0 END,
                   CASE WHEN s.consumed_by IS NULL AND {PendingAt("s.expires_at")} THEN 1 ELSE 0 END,
                   t.wait_key, t.payload_hash,
                   (SELECT COUNT(*) FROM backwave.agent_signals p
                    WHERE p.run_id = :runId AND p.consumed_by IS NULL AND {PendingAt("p.expires_at")} AND ROWNUM <= :cap)
            FROM backwave.workflows w
            LEFT JOIN backwave.agent_signals s ON s.run_id = :runId AND s.dedupe_key = :dedupeKey
            LEFT JOIN backwave.agent_taken_keys t ON t.run_id = :runId AND t.dedupe_key = :dedupeKey
            WHERE w.workflow_id = {CurrentSegment(":workflowId")}
            """,
            connection, transaction);
        command.Parameters.Add(Raw("runId", signal.RunId));
        command.Parameters.Add(Raw("workflowId", signal.WorkflowId));
        command.Parameters.Add(Str("dedupeKey", signal.DedupeKey));
        command.Parameters.Add(Long("now", now.UtcTicks));
        command.Parameters.Add(Int("cap", options.Bounds.MaxPendingSignalsPerRun));
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var same = reader.IsDBNull(3)
            ? null
            : new StoredDedupe(reader.GetString(3), reader.GetOracleBinary(4).Value, reader.GetInt32(5) == 1, reader.GetInt32(6) == 1);
        var taken = reader.IsDBNull(7)
            ? null
            : new StoredDedupe(reader.GetString(7), reader.GetOracleBinary(8).Value, Present: true, Pending: false);
        return new PostFacts(ReadGuid(reader, 0), reader.GetInt32(1) == 1, reader.GetInt32(2) == 1, same, taken, reader.GetInt64(9));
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
    // statement in job id order. A Scheduled successor is due now, so its queue gets a wake-up hint, which
    // DBMS_ALERT sends with the commit.
    private async ValueTask WakeWaitingSuccessorsAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, string waitKey, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var waiting = new List<Guid>();
        await using (var find = Cmd(
            """
            SELECT j.job_id FROM backwave.agent_holds h
            JOIN backwave.jobs j ON j.job_id = h.successor_job_id
            WHERE h.workflow_id = :workflowId AND h.reason = 0 AND h.wait_key = :waitKey
              AND j.state IN (0, 1) AND j.due_time > :now
            """,
            connection, transaction))
        {
            find.Parameters.Add(Raw("workflowId", workflowId));
            find.Parameters.Add(Str("waitKey", waitKey));
            find.Parameters.Add(Tstz("now", now));
            await using var reader = (OracleDataReader)await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                waiting.Add(ReadGuid(reader, 0));
            }
        }
        waiting.Sort();

        var hintQueues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var jobId in waiting)
        {
            var moved = OutLong("moved");
            var state = OutLong("state");
            var queue = new OracleParameter("queue", OracleDbType.Varchar2, 450) { Direction = ParameterDirection.Output };
            await using var move = Cmd(
                """
                BEGIN
                    UPDATE backwave.jobs SET due_time = :now
                    WHERE job_id = :id AND state IN (0, 1) AND due_time > :now
                    RETURNING state, queue INTO :state, :queue;
                    :moved := SQL%ROWCOUNT;
                END;
                """,
                connection, transaction);
            move.Parameters.Add(Tstz("now", now));
            move.Parameters.Add(Raw("id", jobId));
            move.Parameters.Add(state);
            move.Parameters.Add(queue);
            move.Parameters.Add(moved);
            await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            if (((OracleDecimal)moved.Value).ToInt32() == 1 && (JobState)((OracleDecimal)state.Value).ToInt32() == JobState.Scheduled)
            {
                hintQueues.Add(queue.Value.ToString()!);
            }
        }
        foreach (var hintQueue in hintQueues)
        {
            await PublishHintAsync(connection, transaction, hintQueue, cancellationToken).ConfigureAwait(false);
        }
    }

    // A replaced signal expired before any slot took it, and the new one takes its dedupe key. False when an older
    // node's purge deleted the segment after the post read it. The block is one call, so the failed insert takes the
    // delete back with it.
    private async ValueTask<bool> StoreSignalAsync(
        OracleConnection connection, OracleTransaction transaction, SignalPost signal, byte[] hash, DateTimeOffset now,
        bool replace, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"""
            BEGIN
                {(replace ? "DELETE FROM backwave.agent_signals WHERE run_id = :runId AND dedupe_key = :dedupeKey;" : "NULL;")}
                INSERT INTO backwave.agent_signals
                    (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, sender, received_at, expires_at)
                VALUES (:workflowId, :runId, :signalId, :waitKey, :dedupeKey, :hash, :payload, :sender, :receivedAt, :expiresAt);
            END;
            """,
            connection, transaction);
        command.Parameters.Add(Raw("workflowId", signal.WorkflowId));
        command.Parameters.Add(Raw("runId", signal.RunId));
        command.Parameters.Add(Raw("signalId", signal.SignalId));
        command.Parameters.Add(Str("waitKey", signal.WaitKey));
        command.Parameters.Add(Str("dedupeKey", signal.DedupeKey));
        command.Parameters.Add(new OracleParameter("hash", OracleDbType.Raw) { Size = hash.Length, Value = hash });
        command.Parameters.Add(Blob("payload", signal.Payload));
        command.Parameters.Add(Clob("sender", signal.Sender is { } sender ? EncodeTag(sender) : null));
        command.Parameters.Add(Long("receivedAt", now.UtcTicks));
        command.Parameters.Add(LongN("expiresAt", signal.ExpiresAt?.UtcTicks));
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OracleException exception) when (IsMissingParent(exception))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireSignalKey(request.WaitKey, nameof(WaitRequest.WaitKey));
        return InInboxTransactionAsync(
            transaction: null,
            (connection, inbox) => DecideCoreAsync(connection, inbox, request, now, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(WaitDecision Decision, bool Wrote)> DecideCoreAsync(
        OracleConnection connection, OracleTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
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
                "INSERT INTO backwave.agent_timeouts (workflow_id, slot_id) VALUES (:workflowId, :slotId)", connection, transaction);
            timeout.Parameters.Add(Raw("workflowId", request.WorkflowId));
            timeout.Parameters.Add(Raw("slotId", request.SlotId));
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
            now, cancellationToken).ConfigureAwait(false);
        return (held, held is WaitDecision.Held);
    }

    // The lowest-sequence pending signal on the wait key that was received by the deadline and has not expired,
    // claimed for the slot. The claim records the dedupe key under the run, where it outlives the segment that holds
    // the signal. The UPDATE checks consumed_by and the expiry again on the row it changes, and Oracle restarts it
    // when a concurrent write changed them first.
    private async ValueTask<InboxSignal?> ClaimSignalAsync(
        OracleConnection connection, OracleTransaction transaction, WaitRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var claimed = OutLong("claimed");
        await using (var claim = Cmd(
            $"""
            DECLARE
                claimed_sequence NUMBER(19);
            BEGIN
                UPDATE backwave.agent_signals SET consumed_by = :slotId, disposition = 0, consumed_at = :now
                WHERE workflow_id = :workflowId AND consumed_by IS NULL AND {PendingAt("expires_at")}
                  AND sequence = (
                      SELECT MIN(p.sequence) FROM backwave.agent_signals p
                      WHERE p.workflow_id = :workflowId AND p.wait_key = :waitKey AND p.consumed_by IS NULL
                        AND (:deadline IS NULL OR p.received_at <= :deadline) AND {PendingAt("p.expires_at")})
                RETURNING sequence INTO claimed_sequence;
                IF SQL%ROWCOUNT = 0 THEN
                    :claimed := NULL;
                    RETURN;
                END IF;
                MERGE INTO backwave.agent_taken_keys t
                USING (SELECT run_id, dedupe_key, wait_key, payload_hash FROM backwave.agent_signals
                       WHERE workflow_id = :workflowId AND sequence = claimed_sequence) s
                ON (t.run_id = s.run_id AND t.dedupe_key = s.dedupe_key)
                WHEN MATCHED THEN UPDATE SET t.wait_key = s.wait_key, t.payload_hash = s.payload_hash
                WHEN NOT MATCHED THEN INSERT (run_id, dedupe_key, wait_key, payload_hash)
                    VALUES (s.run_id, s.dedupe_key, s.wait_key, s.payload_hash);
                :claimed := claimed_sequence;
            END;
            """,
            connection, transaction))
        {
            claim.Parameters.Add(Raw("slotId", request.SlotId));
            claim.Parameters.Add(Long("now", now.UtcTicks));
            claim.Parameters.Add(Raw("workflowId", request.WorkflowId));
            claim.Parameters.Add(Str("waitKey", request.WaitKey));
            claim.Parameters.Add(LongN("deadline", request.Deadline?.UtcTicks));
            claim.Parameters.Add(claimed);
            await claim.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (((OracleDecimal)claimed.Value).IsNull)
        {
            return null;
        }

        await using var read = Cmd(
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.workflow_id = :workflowId AND s.sequence = :sequence",
            connection, transaction);
        read.Parameters.Add(Raw("workflowId", request.WorkflowId));
        read.Parameters.Add(Long("sequence", ((OracleDecimal)claimed.Value).ToInt64()));
        await using var reader = await ExecuteLobReaderAsync(read, options.Bounds.MaxSignalPayloadBytes, SingleRow, cancellationToken)
            .ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return ReadSignal(reader);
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
            (connection, inbox) => HoldCoreAsync(connection, inbox, request, now, cancellationToken),
            cancellationToken);
    }

    // A new hold passes the slot's consumed claim and its timeout on to the successor, which does the slot's
    // work after the hold. A denied claim stays with the slot.
    private async ValueTask<(WaitDecision Decision, bool Wrote)> HoldCoreAsync(
        OracleConnection connection, OracleTransaction transaction, ControlHoldRequest request, DateTimeOffset now,
        CancellationToken cancellationToken)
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
            now, cancellationToken).ConfigureAwait(false);
        if (held is not WaitDecision.Held)
        {
            return (held, false);
        }
        await using var pass = Cmd(
            """
            BEGIN
                UPDATE backwave.agent_signals SET consumed_by = :successorId
                WHERE workflow_id = :workflowId AND consumed_by = :slotId AND disposition = 0;
                UPDATE backwave.agent_timeouts SET slot_id = :successorId WHERE workflow_id = :workflowId AND slot_id = :slotId;
            END;
            """,
            connection, transaction);
        pass.Parameters.Add(Raw("successorId", request.Successor.JobId));
        pass.Parameters.Add(Raw("workflowId", request.WorkflowId));
        pass.Parameters.Add(Raw("slotId", request.SlotId));
        await pass.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (held, true);
    }

    // Appends the successor through the Core append, whose FOR UPDATE of the workflow row reads the cancel mark,
    // or moves the successor an earlier attempt of the slot appended to this workflow to its due time, unless it
    // ended. Then writes the hold.
    private async ValueTask<WaitDecision> WriteHoldAsync(
        OracleConnection connection, OracleTransaction transaction, NewJob successor, RunHold hold, DateTimeOffset now,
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
                    "UPDATE backwave.jobs SET due_time = :due WHERE job_id = :id AND workflow_id = :workflowId AND state IN (0, 1)",
                    connection, transaction))
                {
                    move.Parameters.Add(Tstz("due", successor.DueTime));
                    move.Parameters.Add(Raw("id", successor.JobId));
                    move.Parameters.Add(Raw("workflowId", hold.WorkflowId));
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
            VALUES (:workflowId, :slotId, :successorId, :reason, :waitKey, :controlId, :deadline, :decidedAt)
            """,
            connection, transaction);
        insert.Parameters.Add(Raw("workflowId", hold.WorkflowId));
        insert.Parameters.Add(Raw("slotId", hold.DecidingSlotId));
        insert.Parameters.Add(Raw("successorId", hold.SuccessorJobId));
        insert.Parameters.Add(Int("reason", (int)hold.Reason));
        insert.Parameters.Add(StrN("waitKey", hold.WaitKey));
        insert.Parameters.Add(RawN("controlId", hold.ControlId));
        insert.Parameters.Add(LongN("deadline", hold.Deadline?.UtcTicks));
        insert.Parameters.Add(Long("decidedAt", hold.DecidedAt.UtcTicks));
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return new WaitDecision.Held(hold);
    }

    // The slot's decision so far and its lease, read after the take of the inbox row of the workflow's run. A slot
    // holds at most one consumed claim, and the lowest sequence reads first.
    private async ValueTask<SlotFacts> TakeInboxAndReadSlotAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, Guid slotId, CancellationToken cancellationToken)
    {
        await TakeInboxAsync(connection, transaction, RunOf(":workflowId"), Raw("workflowId", workflowId), cancellationToken)
            .ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM backwave.workflows WHERE workflow_id = :workflowId) THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.agent_timeouts WHERE workflow_id = :workflowId AND slot_id = :slotId)
                        THEN 1 ELSE 0 END,
                   j.workflow_id, j.state, j.attempt, j.lease_expiry, j.cancel_requested,
                   {SignalColumns},
                   {HoldColumns}
            FROM dual
            LEFT JOIN backwave.jobs j ON j.job_id = :slotId
            LEFT JOIN backwave.agent_signals s ON s.workflow_id = :workflowId AND s.consumed_by = :slotId AND s.disposition = 0
            LEFT JOIN backwave.agent_holds h ON h.workflow_id = :workflowId AND h.deciding_slot_id = :slotId
            ORDER BY s.sequence
            """,
            connection, transaction);
        command.Parameters.Add(Raw("workflowId", workflowId));
        command.Parameters.Add(Raw("slotId", slotId));
        await using var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxSignalPayloadBytes, SingleRow, cancellationToken)
            .ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var lease = reader.IsDBNull(3)
            ? null
            : new SlotLease(
                reader.IsDBNull(2) ? null : ReadGuid(reader, 2),
                ReadState(reader, 3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : ReadTstz(reader, 5),
                reader.GetInt32(6) != 0);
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
        => InInboxTransactionAsync(
            transaction,
            (connection, inbox) => DenySignalCoreAsync(connection, inbox, workflowId, slotId, signalId, cancellationToken),
            cancellationToken);

    private async ValueTask<(SignalDenyResult Result, bool Wrote)> DenySignalCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, Guid slotId, Guid signalId,
        CancellationToken cancellationToken)
    {
        await TakeInboxAsync(connection, transaction, RunOf(":workflowId"), Raw("workflowId", workflowId), cancellationToken)
            .ConfigureAwait(false);
        DenyFacts facts;
        await using (var read = Cmd(
            """
            SELECT s.sequence, s.consumed_by, s.disposition, j.workflow_id, j.state
            FROM dual
            LEFT JOIN (
                SELECT sequence, consumed_by, disposition FROM backwave.agent_signals
                WHERE workflow_id = :workflowId AND signal_id = :signalId
                ORDER BY sequence
                FETCH FIRST 1 ROWS ONLY) s ON 1 = 1
            LEFT JOIN backwave.jobs j ON j.job_id = :slotId
            """,
            connection, transaction))
        {
            read.Parameters.Add(Raw("workflowId", workflowId));
            read.Parameters.Add(Raw("signalId", signalId));
            read.Parameters.Add(Raw("slotId", slotId));
            await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            facts = new DenyFacts(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.IsDBNull(1) ? null : ReadGuid(reader, 1),
                reader.IsDBNull(2) ? null : (SignalDisposition)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : ReadGuid(reader, 3),
                reader.IsDBNull(4) ? null : ReadState(reader, 4));
        }
        if (Denial(facts, workflowId, slotId) is { } decided)
        {
            return (decided, false);
        }
        await using var deny = Cmd(
            "UPDATE backwave.agent_signals SET disposition = 1 WHERE workflow_id = :workflowId AND sequence = :sequence",
            connection, transaction);
        deny.Parameters.Add(Raw("workflowId", workflowId));
        deny.Parameters.Add(Long("sequence", facts.Sequence!.Value));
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
            (connection, inbox) => ExpireSignalsCoreAsync(connection, inbox, runId, waitKey, throughSequence, now, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<(int Result, bool Wrote)> ExpireSignalsCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid runId, string waitKey, long throughSequence,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await TakeInboxAsync(connection, transaction, ":runId", Raw("runId", runId), cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"""
            UPDATE backwave.agent_signals SET expires_at = :now
            WHERE run_id = :runId AND consumed_by IS NULL AND {PendingAt("expires_at")}
              AND wait_key = :waitKey AND sequence <= :through
            """,
            connection, transaction);
        command.Parameters.Add(Long("now", now.UtcTicks));
        command.Parameters.Add(Raw("runId", runId));
        command.Parameters.Add(Str("waitKey", waitKey));
        command.Parameters.Add(Long("through", throughSequence));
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
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.run_id = :runId AND s.wait_key = :waitKey ORDER BY s.sequence",
            connection);
        command.Parameters.Add(Raw("runId", runId));
        command.Parameters.Add(Str("waitKey", waitKey));
        return await ReadSignalsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The page is in the byte order of the RAW slot id.
        await using var command = Cmd(
            $"""
            SELECT {HoldColumns} FROM backwave.agent_holds h
            JOIN backwave.jobs j ON j.job_id = h.successor_job_id
            WHERE h.control_id = :controlId{(after is null ? "" : " AND h.deciding_slot_id > :after")}
              AND j.state IN (0, 1) AND j.due_time > :now
            ORDER BY h.deciding_slot_id
            FETCH FIRST :take ROWS ONLY
            """,
            connection);
        command.Parameters.Add(Raw("controlId", controlId));
        if (after is { } afterId)
        {
            command.Parameters.Add(Raw("after", afterId));
        }
        command.Parameters.Add(Tstz("now", now));
        command.Parameters.Add(Int("take", Math.Min(limit, options.Bounds.MaxMonitorPageSize)));
        var holds = new List<RunHold>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            holds.Add(ReadHold(reader));
        }
        return holds;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {SignalColumns} FROM backwave.agent_signals s WHERE s.workflow_id = :workflowId ORDER BY s.sequence",
            connection);
        command.Parameters.Add(Raw("workflowId", workflowId));
        return await ReadSignalsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {HoldColumns} FROM backwave.agent_holds h WHERE h.workflow_id = :workflowId ORDER BY h.sequence",
            connection);
        command.Parameters.Add(Raw("workflowId", workflowId));
        var holds = new List<RunHold>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            holds.Add(ReadHold(reader));
        }
        return holds;
    }

    // Runs one inbox op in the caller's transaction, or in one of its own that commits only when the op wrote.
    // A wake-up hint goes out with the commit, since DBMS_ALERT.SIGNAL is transactional.
    private async ValueTask<T> InInboxTransactionAsync<T>(
        DbTransaction? transaction,
        Func<OracleConnection, OracleTransaction, ValueTask<(T Result, bool Wrote)>> op,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            return (await op(callerConnection, callerTransaction).ConfigureAwait(false)).Result;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var (result, wrote) = await op(connection, ownTransaction).ConfigureAwait(false);
        if (wrote)
        {
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private async ValueTask<IReadOnlyList<InboxSignal>> ReadSignalsAsync(OracleCommand command, CancellationToken cancellationToken)
    {
        var signals = new List<InboxSignal>();
        await using var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxSignalPayloadBytes, LobFetchWindowRows, cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            signals.Add(ReadSignal(reader));
        }
        return signals;
    }

    // A sender is free text, so "" is stored as CHR(1), as a tag is.
    private static InboxSignal ReadSignal(OracleDataReader reader, int at = 0) => new()
    {
        WorkflowId = ReadGuid(reader, at),
        Sequence = reader.GetInt64(at + 1),
        RunId = ReadGuid(reader, at + 2),
        SignalId = ReadGuid(reader, at + 3),
        WaitKey = reader.GetString(at + 4),
        DedupeKey = reader.GetString(at + 5),
        PayloadHash = reader.GetOracleBinary(at + 6).Value,
        Payload = ReadBytes(reader, at + 7),
        Sender = ReadTextOrNull(reader, at + 8) is { } sender ? DecodeTag(sender) : null,
        ReceivedAt = Instant(reader.GetInt64(at + 9)),
        ExpiresAt = reader.IsDBNull(at + 10) ? null : Instant(reader.GetInt64(at + 10)),
        ConsumedBy = reader.IsDBNull(at + 11) ? null : ReadGuid(reader, at + 11),
        Disposition = reader.IsDBNull(at + 12) ? null : (SignalDisposition)reader.GetInt32(at + 12),
        ConsumedAt = reader.IsDBNull(at + 13) ? null : Instant(reader.GetInt64(at + 13)),
    };

    private static RunHold ReadHold(OracleDataReader reader, int at = 0) => new()
    {
        WorkflowId = ReadGuid(reader, at),
        DecidingSlotId = ReadGuid(reader, at + 1),
        SuccessorJobId = ReadGuid(reader, at + 2),
        Reason = (HoldReason)reader.GetInt32(at + 3),
        WaitKey = reader.IsDBNull(at + 4) ? null : reader.GetString(at + 4),
        ControlId = reader.IsDBNull(at + 5) ? null : ReadGuid(reader, at + 5),
        Deadline = reader.IsDBNull(at + 6) ? null : Instant(reader.GetInt64(at + 6)),
        DecidedAt = Instant(reader.GetInt64(at + 7)),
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
