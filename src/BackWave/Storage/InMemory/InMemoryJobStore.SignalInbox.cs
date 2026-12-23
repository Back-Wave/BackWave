using System.Data.Common;
using System.Security.Cryptography;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : ISignalInboxStore
{
    // Signals, holds, and the slots that timed out, per workflow, removed with it. A workflow's inbox
    // version moves on every signal, claim, hold, and timeout it gets, so a buffered post can tell at commit
    // that the inbox changed under it: the In-Memory stand-in for the inbox row lock a SQL store holds until
    // the commit.
    private readonly Dictionary<Guid, List<InboxSignal>> _signals = [];
    private readonly Dictionary<Guid, List<RunHold>> _holds = [];
    private readonly Dictionary<Guid, HashSet<Guid>> _timeouts = [];
    private readonly Dictionary<Guid, long> _inboxVersions = [];
    private long _nextSignalSequence;

    // The dedupe keys a slot took, per run, with the wait key and payload hash of the signal it took. A purge of the
    // segment that took a signal keeps them; they go once no workflow holds the run's $run row or one of its signals.
    private readonly Dictionary<Guid, Dictionary<string, (string WaitKey, byte[] Hash)>> _takenKeys = [];

    /// <inheritdoc/>
    public ValueTask<SignalPostResult> PostSignalAsync(
        SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        RequireKey(signal.WaitKey, nameof(SignalPost.WaitKey));
        RequireKey(signal.DedupeKey, nameof(SignalPost.DedupeKey));
        if (signal.Payload.Length > _bounds.MaxSignalPayloadBytes)
        {
            throw new ArgumentException(
                $"A signal payload is {signal.Payload.Length} bytes, more than the MaxSignalPayloadBytes bound of {_bounds.MaxSignalPayloadBytes}.",
                nameof(signal));
        }
        var hash = SHA256.HashData(signal.Payload.Span);

        if (transaction is not null)
        {
            if (transaction is not InMemoryTransaction memoryTransaction || memoryTransaction.Store != this)
            {
                throw new ArgumentException(
                    "The In-Memory Store only enlists in transactions created by its own BeginTransaction().",
                    nameof(transaction));
            }

            lock (_gate)
            {
                signal = signal with { WorkflowId = CurrentSegmentLocked(signal.WorkflowId) };
                var (result, wakes) = PlanPostLocked(signal, hash, now, memoryTransaction.PendingSignals);
                if (result is SignalPostResult.Posted or SignalPostResult.AlreadyPresent)
                {
                    memoryTransaction.AddPendingSignal(new PendingSignal(
                        signal, hash, now, result, InboxVersionLocked(signal.WorkflowId), [.. wakes.Select(id => _jobs[id])]));
                }
                return ValueTask.FromResult(result);
            }
        }

        lock (_gate)
        {
            signal = signal with { WorkflowId = CurrentSegmentLocked(signal.WorkflowId) };
            var (result, wakes) = PlanPostLocked(signal, hash, now, []);
            if (result is SignalPostResult.Posted or SignalPostResult.AlreadyPresent)
            {
                ApplyPostLocked(signal, hash, now, result, wakes);
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// What a post does, and the wait successors it wakes, from committed state and the signals already
    /// buffered in the same transaction. The caller must hold the gate.
    /// </summary>
    private (SignalPostResult Result, IReadOnlyList<Guid> Wakes) PlanPostLocked(
        SignalPost signal, byte[] hash, DateTimeOffset now, IReadOnlyList<PendingSignal> buffered)
    {
        if (!_workflows.ContainsKey(signal.WorkflowId) || _cancelledWorkflows.Contains(signal.WorkflowId)
            || !_jobs.Values.Any(j => j.WorkflowId == signal.WorkflowId && !j.State.IsTerminal()))
        {
            return (SignalPostResult.RunEnded, []);
        }
        var ofRun = _signals.Values.SelectMany(s => s).Where(s => s.RunId == signal.RunId)
            .Select(s => (s.DedupeKey, s.WaitKey, Hash: s.PayloadHash.ToArray(), Pending: s.ConsumedBy is null && Counts(s.ExpiresAt, now),
                Present: s.ConsumedBy is not null || Counts(s.ExpiresAt, now)))
            .Concat(buffered.Where(p => p.Result == SignalPostResult.Posted && p.Signal.RunId == signal.RunId)
                .Select(p => (p.Signal.DedupeKey, p.Signal.WaitKey, p.Hash, Pending: Counts(p.Signal.ExpiresAt, now), Present: Counts(p.Signal.ExpiresAt, now))))
            .Concat(_takenKeys.GetValueOrDefault(signal.RunId)?.Select(t => (DedupeKey: t.Key, t.Value.WaitKey, t.Value.Hash, Pending: false, Present: true)) ?? [])
            .ToList();
        if (ofRun.FirstOrDefault(s => s.Present && s.DedupeKey == signal.DedupeKey) is { DedupeKey: not null } same)
        {
            return same.WaitKey == signal.WaitKey && same.Hash.AsSpan().SequenceEqual(hash)
                ? (SignalPostResult.AlreadyPresent, same.Pending ? WakesLocked(signal.WorkflowId, signal.WaitKey, now) : [])
                : (SignalPostResult.Conflict, []);
        }
        return ofRun.Count(s => s.Pending) >= _bounds.MaxPendingSignalsPerRun
            ? (SignalPostResult.InboxFull, [])
            : (SignalPostResult.Posted, WakesLocked(signal.WorkflowId, signal.WaitKey, now));
    }

    private static bool Counts(DateTimeOffset? expiresAt, DateTimeOffset now) => expiresAt is not { } expiry || expiry > now;

    /// <summary>The successors of the workflow's wait holds on <paramref name="waitKey"/> that still wait past <paramref name="now"/>.</summary>
    private List<Guid> WakesLocked(Guid workflowId, string waitKey, DateTimeOffset now)
        => [.. HoldsOfLocked(workflowId)
            .Where(h => h.Reason == HoldReason.Wait && h.WaitKey == waitKey)
            .Select(h => h.SuccessorJobId)
            .Where(id => _jobs.TryGetValue(id, out var job) && IsReschedulable(job.State) && job.DueTime > now)];

    private void ApplyPostLocked(SignalPost signal, byte[] hash, DateTimeOffset now, SignalPostResult result, IReadOnlyList<Guid> wakes)
    {
        if (result == SignalPostResult.Posted)
        {
            foreach (var signals in _signals.Values)
            {
                signals.RemoveAll(s => s.RunId == signal.RunId && s.DedupeKey == signal.DedupeKey);
            }
            SignalsOfLocked(signal.WorkflowId).Add(new InboxSignal
            {
                Sequence = ++_nextSignalSequence,
                RunId = signal.RunId,
                WorkflowId = signal.WorkflowId,
                SignalId = signal.SignalId,
                WaitKey = signal.WaitKey,
                DedupeKey = signal.DedupeKey,
                PayloadHash = hash,
                Payload = signal.Payload.ToArray(),
                Sender = signal.Sender,
                ReceivedAt = now,
                ExpiresAt = signal.ExpiresAt,
            });
            BumpInboxVersionLocked(signal.WorkflowId);
        }
        foreach (var id in wakes)
        {
            _jobs[id] = _jobs[id] with { DueTime = now };
        }
    }

    /// <summary>
    /// Fails the commit when a buffered post no longer holds: the workflow's inbox moved, a slot it wakes
    /// changed, or the post, after the posts buffered before it, would now decide otherwise. A SQL store holds
    /// the run's inbox row until the commit, so none of these can happen there. The caller must hold the gate.
    /// </summary>
    private void ValidatePendingSignalLocked(PendingSignal pending, IReadOnlyList<PendingSignal> before)
    {
        var workflowId = pending.Signal.WorkflowId;
        if (InboxVersionLocked(workflowId) != pending.InboxVersion)
        {
            throw new InvalidOperationException(
                $"Transactional signal commit failed for workflow {workflowId}: its inbox changed since the post.");
        }
        foreach (var seen in pending.Wakes)
        {
            if (!_jobs.TryGetValue(seen.JobId, out var current)
                || current.State != seen.State || current.Attempt != seen.Attempt || current.DueTime != seen.DueTime)
            {
                throw new InvalidOperationException(
                    $"Transactional signal commit failed for workflow {workflowId}: the waiting slot {seen.JobId} changed since the post.");
            }
        }
        var (result, wakes) = PlanPostLocked(pending.Signal, pending.Hash, pending.Now, before);
        if (result != pending.Result || !wakes.SequenceEqual(pending.Wakes.Select(w => w.JobId)))
        {
            throw new InvalidOperationException(
                $"Transactional signal commit failed for workflow {workflowId}: the post now returns {result}, not {pending.Result}.");
        }
    }

    private void ApplyPendingSignalLocked(PendingSignal pending)
        => ApplyPostLocked(pending.Signal, pending.Hash, pending.Now, pending.Result, [.. pending.Wakes.Select(w => w.JobId)]);

    /// <inheritdoc/>
    public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireKey(request.WaitKey, nameof(WaitRequest.WaitKey));
        lock (_gate)
        {
            if (EarlierOrEndedLocked(request.WorkflowId, request.SlotId) is { } decided)
            {
                return ValueTask.FromResult(decided);
            }

            var signals = SignalsOfLocked(request.WorkflowId);
            var next = signals.FindIndex(s => s.ConsumedBy is null && s.WaitKey == request.WaitKey
                && (request.Deadline is not { } deadline || s.ReceivedAt <= deadline)
                && Counts(s.ExpiresAt, now));
            if (next >= 0)
            {
                var claim = signals[next] with { ConsumedBy = request.SlotId, Disposition = SignalDisposition.Consumed, ConsumedAt = now };
                signals[next] = claim;
                TakenKeysOfLocked(claim.RunId)[claim.DedupeKey] = (claim.WaitKey, claim.PayloadHash.ToArray());
                BumpInboxVersionLocked(request.WorkflowId);
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.Claimed(claim));
            }
            if (request.Deadline is { } due && now >= due)
            {
                if (!_timeouts.TryGetValue(request.WorkflowId, out var timedOut))
                {
                    timedOut = [];
                    _timeouts[request.WorkflowId] = timedOut;
                }
                timedOut.Add(request.SlotId);
                BumpInboxVersionLocked(request.WorkflowId);
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.TimedOut());
            }

            return ValueTask.FromResult(HoldLocked(request.Successor, new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = HoldReason.Wait,
                WaitKey = request.WaitKey,
                Deadline = request.Deadline,
                DecidedAt = now,
            }, now));
        }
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
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            if (memoryTransaction?.PendingHolds.FirstOrDefault(p => p.Request.SlotId == request.SlotId) is { } buffered)
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.Held(ControlHold(buffered.Request, buffered.Now)));
            }
            if (EarlierHoldOrEndedLocked(request.WorkflowId, request.SlotId, (request.Attempt, now)) is { } decided)
            {
                return ValueTask.FromResult(decided);
            }
            if (memoryTransaction is null)
            {
                return ValueTask.FromResult(ControlHoldLocked(request, now));
            }
            if (_cancelledWorkflows.Contains(request.WorkflowId))
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.RunEnded());
            }
            memoryTransaction.AddPendingHold(new PendingHold(request, now, InboxVersionLocked(request.WorkflowId), _jobs[request.SlotId]));
            return ValueTask.FromResult<WaitDecision>(new WaitDecision.Held(ControlHold(request, now)));
        }
    }

    /// <inheritdoc/>
    public ValueTask<SignalDenyResult> DenySignalAsync(
        Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            if (memoryTransaction?.PendingDenials.Any(d => d.SlotId == slotId && d.SignalId == signalId) is true)
            {
                return ValueTask.FromResult(SignalDenyResult.Denied);
            }
            var decided = DenialLocked(workflowId, slotId, signalId);
            if (decided is not null)
            {
                return ValueTask.FromResult(decided.Value);
            }
            if (memoryTransaction is null)
            {
                DenyLocked(workflowId, signalId);
            }
            else
            {
                memoryTransaction.AddPendingDenial(new PendingDenial(workflowId, slotId, signalId, InboxVersionLocked(workflowId), _jobs[slotId]));
            }
            return ValueTask.FromResult(SignalDenyResult.Denied);
        }
    }

    /// <summary>
    /// What a denial of <paramref name="signalId"/> by <paramref name="slotId"/> returns without writing, or
    /// null when it denies the slot's consumed claim. The caller must hold the gate.
    /// </summary>
    private SignalDenyResult? DenialLocked(Guid workflowId, Guid slotId, Guid signalId)
    {
        var signal = _signals.GetValueOrDefault(workflowId)?.FirstOrDefault(s => s.SignalId == signalId);
        if (signal is { Disposition: SignalDisposition.Denied } && signal.ConsumedBy == slotId)
        {
            return SignalDenyResult.Denied;
        }
        if (!_jobs.TryGetValue(slotId, out var slot) || slot.WorkflowId != workflowId || slot.State != JobState.Leased)
        {
            return SignalDenyResult.NotLive;
        }
        return signal is { Disposition: SignalDisposition.Consumed } && signal.ConsumedBy == slotId ? null : SignalDenyResult.NotClaimed;
    }

    private void DenyLocked(Guid workflowId, Guid signalId)
    {
        var signals = SignalsOfLocked(workflowId);
        var index = signals.FindIndex(s => s.SignalId == signalId);
        signals[index] = signals[index] with { Disposition = SignalDisposition.Denied };
        BumpInboxVersionLocked(workflowId);
    }

    /// <summary>
    /// Fails the commit when a buffered denial no longer holds: the workflow's inbox moved, or the slot changed,
    /// since the call. A SQL store holds the run's inbox row until the commit, so neither can happen there.
    /// The caller must hold the gate.
    /// </summary>
    private void ValidatePendingDenialLocked(PendingDenial pending)
    {
        if (InboxVersionLocked(pending.WorkflowId) != pending.InboxVersion
            || !_jobs.TryGetValue(pending.SlotId, out var slot) || slot.State != pending.Slot.State || slot.Attempt != pending.Slot.Attempt)
        {
            throw new InvalidOperationException(
                $"Transactional signal denial commit failed for slot {pending.SlotId}: its inbox or the slot changed since the denial.");
        }
    }

    private void ApplyPendingDenialLocked(PendingDenial pending) => DenyLocked(pending.WorkflowId, pending.SignalId);

    /// <inheritdoc/>
    public ValueTask<int> ExpireSignalsAsync(
        Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        RequireKey(waitKey, nameof(waitKey));
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            var expiring = ExpiringLocked(runId, waitKey, throughSequence, now);
            if (memoryTransaction is null)
            {
                ExpireLocked(expiring, now);
            }
            else
            {
                memoryTransaction.AddPendingExpiry(new PendingExpiry(runId, waitKey, throughSequence, now, expiring));
            }
            return ValueTask.FromResult(expiring.Count);
        }
    }

    /// <summary>
    /// The signals of the run on the wait key up to <paramref name="throughSequence"/> that no slot claimed and
    /// that have not expired at <paramref name="now"/>, in every workflow. The caller must hold the gate.
    /// </summary>
    private HashSet<Guid> ExpiringLocked(Guid runId, string waitKey, long throughSequence, DateTimeOffset now)
        => [.. _signals.Values.SelectMany(s => s)
            .Where(s => s.RunId == runId && s.WaitKey == waitKey && s.Sequence <= throughSequence && s.ConsumedBy is null && Counts(s.ExpiresAt, now))
            .Select(s => s.SignalId)];

    private void ExpireLocked(IReadOnlySet<Guid> signalIds, DateTimeOffset now)
    {
        foreach (var (workflowId, signals) in _signals)
        {
            for (var i = 0; i < signals.Count; i++)
            {
                if (signalIds.Contains(signals[i].SignalId))
                {
                    signals[i] = signals[i] with { ExpiresAt = now };
                    BumpInboxVersionLocked(workflowId);
                }
            }
        }
    }

    /// <summary>
    /// Fails the commit when a buffered expiry no longer holds: the signals it would expire now differ from the
    /// ones it saw. A SQL store holds the run's inbox row until the commit, so they cannot differ there. The
    /// caller must hold the gate.
    /// </summary>
    private void ValidatePendingExpiryLocked(PendingExpiry pending)
    {
        if (!ExpiringLocked(pending.RunId, pending.WaitKey, pending.ThroughSequence, pending.Now).SetEquals(pending.SignalIds))
        {
            throw new InvalidOperationException(
                $"Transactional signal expiry commit failed for run {pending.RunId}: its signals on '{pending.WaitKey}' changed since the expiry.");
        }
    }

    private void ApplyPendingExpiryLocked(PendingExpiry pending) => ExpireLocked(pending.SignalIds, pending.Now);

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        limit = Math.Min(limit, _bounds.MaxMonitorPageSize);
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<RunHold>>(
            [
                .. _holds.Values.SelectMany(h => h)
                    .Where(h => h.ControlId == controlId && (after is not { } last || h.DecidingSlotId.CompareTo(last) > 0)
                        && _jobs.TryGetValue(h.SuccessorJobId, out var successor) && IsReschedulable(successor.State) && successor.DueTime > now)
                    .OrderBy(h => h.DecidingSlotId)
                    .Take(limit),
            ]);
        }
    }

    /// <summary>
    /// The decision the slot made before, or, when it made none, why it cannot decide now: the workflow is
    /// gone, the slot is not leased, or it has a pending cancel. Null when the slot is live and undecided.
    /// The caller must hold the gate.
    /// </summary>
    private WaitDecision? EarlierOrEndedLocked(Guid workflowId, Guid slotId)
    {
        if (_signals.TryGetValue(workflowId, out var signals)
            && signals.FirstOrDefault(s => s.ConsumedBy == slotId && s.Disposition == SignalDisposition.Consumed) is { } claimed)
        {
            return new WaitDecision.Claimed(claimed);
        }
        if (_timeouts.TryGetValue(workflowId, out var timedOut) && timedOut.Contains(slotId))
        {
            return new WaitDecision.TimedOut();
        }
        return EarlierHoldOrEndedLocked(workflowId, slotId);
    }

    /// <summary>
    /// The hold the slot wrote before, or, when it wrote none, why it cannot hold now: the workflow is gone, the
    /// slot is not leased, or it has a pending cancel. With a <paramref name="holder"/>, the slot must be leased
    /// by that attempt with its lease unexpired at that instant. Null when the slot is live and has not held,
    /// also when it claimed a signal or timed out before. The caller must hold the gate.
    /// </summary>
    private WaitDecision? EarlierHoldOrEndedLocked(Guid workflowId, Guid slotId, (int Attempt, DateTimeOffset Now)? holder = null)
    {
        if (!_workflows.ContainsKey(workflowId))
        {
            return new WaitDecision.RunEnded();
        }
        if (HoldsOfLocked(workflowId).FirstOrDefault(h => h.DecidingSlotId == slotId) is { } held)
        {
            return new WaitDecision.Held(held);
        }
        if (!_jobs.TryGetValue(slotId, out var slot) || slot.WorkflowId != workflowId || slot.State != JobState.Leased
            || holder is { } asking && (slot.Attempt != asking.Attempt || slot.LeaseExpiry <= asking.Now))
        {
            return new WaitDecision.NotLive();
        }
        return slot.CancelRequested ? new WaitDecision.RunEnded() : null;
    }

    /// <summary>
    /// Writes the control hold of <paramref name="request"/>, and passes the slot's earlier consumed claim or timeout
    /// on to the successor, which does the slot's work after the hold. A denied claim stays with the slot. The caller
    /// must hold the gate.
    /// </summary>
    private WaitDecision ControlHoldLocked(ControlHoldRequest request, DateTimeOffset now)
    {
        var decided = HoldLocked(request.Successor, ControlHold(request, now), now);
        if (decided is WaitDecision.Held)
        {
            var signals = SignalsOfLocked(request.WorkflowId);
            var claimed = signals.FindIndex(s => s.ConsumedBy == request.SlotId && s.Disposition == SignalDisposition.Consumed);
            if (claimed >= 0)
            {
                signals[claimed] = signals[claimed] with { ConsumedBy = request.Successor.JobId };
            }
            if (_timeouts.TryGetValue(request.WorkflowId, out var timedOut) && timedOut.Remove(request.SlotId))
            {
                timedOut.Add(request.Successor.JobId);
            }
        }
        return decided;
    }

    /// <summary>
    /// Appends <paramref name="successor"/>, or moves the one an earlier attempt of the slot appended to its due
    /// time, and writes <paramref name="hold"/>. The caller must hold the gate.
    /// </summary>
    private WaitDecision HoldLocked(NewJob successor, RunHold hold, DateTimeOffset now)
    {
        var append = new WorkflowDefinition { WorkflowId = hold.WorkflowId, Members = [successor], IsAppend = true }
            .WithDistinctParents();
        var appended = ValidateWorkflowLocked(
            append, jobExists: _jobs.ContainsKey, workflowExists: _workflows.ContainsKey, isExistingMember: id => IsMemberLocked(id, hold.WorkflowId));
        switch (appended)
        {
            case WorkflowEnqueueResult.Ok:
                ApplyWorkflowLocked(append, now);
                break;
            case WorkflowEnqueueResult.DuplicateMember:
                var earlier = _jobs[successor.JobId];
                if (IsReschedulable(earlier.State))
                {
                    _jobs[successor.JobId] = earlier with { DueTime = successor.DueTime };
                }
                break;
            case WorkflowEnqueueResult.WorkflowCancelled or WorkflowEnqueueResult.WorkflowNotFound:
                return new WaitDecision.RunEnded();
            default:
                throw new InvalidOperationException(
                    $"The successor {successor.JobId} of slot {hold.DecidingSlotId} was rejected: {appended}.");
        }
        HoldsOfLocked(hold.WorkflowId).Add(hold);
        BumpInboxVersionLocked(hold.WorkflowId);
        return new WaitDecision.Held(hold);
    }

    private static RunHold ControlHold(ControlHoldRequest request, DateTimeOffset now) => new()
    {
        WorkflowId = request.WorkflowId,
        DecidingSlotId = request.SlotId,
        SuccessorJobId = request.Successor.JobId,
        Reason = request.Reason,
        ControlId = request.ControlId,
        DecidedAt = now,
    };

    /// <summary>
    /// Fails the commit when a buffered hold no longer holds: the workflow's inbox moved, or the slot changed,
    /// since the call. A SQL store holds the run's inbox row until the commit, so neither can happen there.
    /// The caller must hold the gate.
    /// </summary>
    private void ValidatePendingHoldLocked(PendingHold pending)
    {
        var (request, seen) = (pending.Request, pending.Slot);
        if (InboxVersionLocked(request.WorkflowId) != pending.InboxVersion || !_workflows.ContainsKey(request.WorkflowId)
            || !_jobs.TryGetValue(request.SlotId, out var slot) || slot.State != seen.State || slot.Attempt != seen.Attempt
            || slot.CancelRequested || _cancelledWorkflows.Contains(request.WorkflowId))
        {
            throw new InvalidOperationException(
                $"Transactional hold commit failed for slot {request.SlotId}: its run or the slot changed since the hold.");
        }
    }

    private void ApplyPendingHoldLocked(PendingHold pending)
    {
        if (ControlHoldLocked(pending.Request, pending.Now) is not WaitDecision.Held)
        {
            throw new InvalidOperationException($"Transactional hold commit failed for slot {pending.Request.SlotId}: the run ended.");
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<InboxSignal>>(
                _signals.TryGetValue(workflowId, out var signals) ? [.. signals] : []);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
    {
        RequireKey(waitKey, nameof(waitKey));
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<InboxSignal>>(
                [.. _signals.Values.SelectMany(s => s).Where(s => s.RunId == runId && s.WaitKey == waitKey).OrderBy(s => s.Sequence)]);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<RunHold>>(_holds.TryGetValue(workflowId, out var holds) ? [.. holds] : []);
        }
    }

    private List<InboxSignal> SignalsOfLocked(Guid workflowId)
    {
        if (!_signals.TryGetValue(workflowId, out var signals))
        {
            signals = [];
            _signals[workflowId] = signals;
        }
        return signals;
    }

    private List<RunHold> HoldsOfLocked(Guid workflowId)
    {
        if (!_holds.TryGetValue(workflowId, out var holds))
        {
            holds = [];
            _holds[workflowId] = holds;
        }
        return holds;
    }

    private long InboxVersionLocked(Guid workflowId) => _inboxVersions.GetValueOrDefault(workflowId);

    private void BumpInboxVersionLocked(Guid workflowId) => _inboxVersions[workflowId] = InboxVersionLocked(workflowId) + 1;

    private Dictionary<string, (string WaitKey, byte[] Hash)> TakenKeysOfLocked(Guid runId)
    {
        if (!_takenKeys.TryGetValue(runId, out var taken))
        {
            taken = new(StringComparer.Ordinal);
            _takenKeys[runId] = taken;
        }
        return taken;
    }

    /// <summary>The runs whose taken keys may go with <paramref name="workflowId"/>: its <c>$run</c> row's and its signals'. The caller must hold the gate.</summary>
    private HashSet<Guid> RunsOfInboxLocked(Guid workflowId)
    {
        var runs = _signals.GetValueOrDefault(workflowId)?.Select(s => s.RunId).ToHashSet() ?? [];
        if (_runAttributes.GetValueOrDefault(workflowId)?.FirstOrDefault(a => a.Key == RunAttribute.RunKey) is { } run)
        {
            runs.Add(Guid.Parse(run.Value));
        }
        return runs;
    }

    /// <summary>
    /// Removes the inbox of <paramref name="workflowId"/>, and the taken keys of each of <paramref name="runs"/> that no
    /// workflow left holds a <c>$run</c> row or a signal of. The caller must hold the gate and remove the workflow's run
    /// index rows first.
    /// </summary>
    private void RemoveInboxLocked(Guid workflowId, IEnumerable<Guid> runs)
    {
        _signals.Remove(workflowId);
        _holds.Remove(workflowId);
        _timeouts.Remove(workflowId);
        _inboxVersions.Remove(workflowId);
        foreach (var run in runs)
        {
            if (!_runIndex.ContainsKey((RunAttribute.RunKey, run.ToString("D"))) && !_signals.Values.Any(signals => signals.Any(s => s.RunId == run)))
            {
                _takenKeys.Remove(run);
            }
        }
    }

    private static void RequireKey(string key, string name)
    {
        if (string.IsNullOrEmpty(key) || key.Length > InboxSignal.MaxKeyLength)
        {
            throw new ArgumentException($"A signal {name} must be 1 to {InboxSignal.MaxKeyLength} characters; got {key?.Length ?? 0}.", name);
        }
    }
}
