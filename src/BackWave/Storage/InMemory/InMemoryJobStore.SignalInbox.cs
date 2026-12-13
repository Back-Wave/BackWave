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
            if (!_workflows.ContainsKey(request.WorkflowId))
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.RunEnded());
            }
            var signals = SignalsOfLocked(request.WorkflowId);
            if (signals.FirstOrDefault(s => s.ConsumedBy == request.SlotId) is { } claimed)
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.Claimed(claimed));
            }
            var holds = HoldsOfLocked(request.WorkflowId);
            if (holds.FirstOrDefault(h => h.DecidingSlotId == request.SlotId) is { } held)
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.Held(held));
            }
            if (_timeouts.TryGetValue(request.WorkflowId, out var timedOut) && timedOut.Contains(request.SlotId))
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.TimedOut());
            }
            if (!_jobs.TryGetValue(request.SlotId, out var slot) || slot.WorkflowId != request.WorkflowId || slot.State != JobState.Leased)
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.NotLive());
            }
            if (slot.CancelRequested)
            {
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.RunEnded());
            }

            var next = signals.FindIndex(s => s.ConsumedBy is null && s.WaitKey == request.WaitKey
                && (request.Deadline is not { } deadline || s.ReceivedAt <= deadline)
                && Counts(s.ExpiresAt, now));
            if (next >= 0)
            {
                var claim = signals[next] with { ConsumedBy = request.SlotId, Disposition = SignalDisposition.Consumed, ConsumedAt = now };
                signals[next] = claim;
                BumpInboxVersionLocked(request.WorkflowId);
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.Claimed(claim));
            }
            if (request.Deadline is { } due && now >= due)
            {
                if (timedOut is null)
                {
                    timedOut = [];
                    _timeouts[request.WorkflowId] = timedOut;
                }
                timedOut.Add(request.SlotId);
                BumpInboxVersionLocked(request.WorkflowId);
                return ValueTask.FromResult<WaitDecision>(new WaitDecision.TimedOut());
            }

            var append = new WorkflowDefinition { WorkflowId = request.WorkflowId, Members = [request.Successor], IsAppend = true }
                .WithDistinctParents();
            var appended = ValidateWorkflowLocked(
                append, jobExists: _jobs.ContainsKey, workflowExists: _workflows.ContainsKey, isExistingMember: id => IsMemberLocked(id, request.WorkflowId));
            switch (appended)
            {
                case WorkflowEnqueueResult.Ok:
                    ApplyWorkflowLocked(append, now);
                    break;
                case WorkflowEnqueueResult.DuplicateMember:
                    break;
                case WorkflowEnqueueResult.WorkflowCancelled or WorkflowEnqueueResult.WorkflowNotFound:
                    return ValueTask.FromResult<WaitDecision>(new WaitDecision.RunEnded());
                default:
                    throw new InvalidOperationException(
                        $"The wait successor {request.Successor.JobId} of slot {request.SlotId} was rejected: {appended}.");
            }
            var hold = new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = HoldReason.Wait,
                WaitKey = request.WaitKey,
                Deadline = request.Deadline,
                DecidedAt = now,
            };
            holds.Add(hold);
            BumpInboxVersionLocked(request.WorkflowId);
            return ValueTask.FromResult<WaitDecision>(new WaitDecision.Held(hold));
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

    private void RemoveInboxLocked(Guid workflowId)
    {
        _signals.Remove(workflowId);
        _holds.Remove(workflowId);
        _timeouts.Remove(workflowId);
        _inboxVersions.Remove(workflowId);
    }

    private static void RequireKey(string key, string name)
    {
        if (string.IsNullOrEmpty(key) || key.Length > InboxSignal.MaxKeyLength)
        {
            throw new ArgumentException($"A signal {name} must be 1 to {InboxSignal.MaxKeyLength} characters; got {key?.Length ?? 0}.", name);
        }
    }
}
