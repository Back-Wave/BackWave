using System.Data.Common;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IRunContinuationStore
{
    // Each segment a run continued from, and the segment it continued in. Removed with the old segment.
    private readonly Dictionary<Guid, Guid> _continuedIn = [];

    /// <inheritdoc/>
    public ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
        RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        ArgumentNullException.ThrowIfNull(continuation.Segment);
        ArgumentNullException.ThrowIfNull(continuation.Attributes);
        ArgumentNullException.ThrowIfNull(continuation.States);
        if (continuation.Segment.IsAppend)
        {
            throw new ArgumentException("A run continues in a new workflow, so its segment cannot be an append.", nameof(continuation));
        }
        if (continuation.Attributes.Any(a => a is null))
        {
            throw new ArgumentException("A continuation's attributes hold a null.", nameof(continuation));
        }
        StateBlobAddress.Validate(continuation.OutputAddress);
        foreach (var address in continuation.States)
        {
            StateBlobAddress.Validate(address);
        }
        if (continuation.Output.Length > _bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(continuation.Segment.WorkflowId, continuation.Output.Length, _bounds.MaxStateBlobBytes);
        }
        continuation = continuation with { Segment = continuation.Segment.WithDistinctParents() };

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
                var result = PlanContinueLocked(continuation, memoryTransaction);
                if (result == WorkflowEnqueueResult.Ok)
                {
                    memoryTransaction.AddPendingContinuation(new PendingContinuation(continuation, now, InboxVersionLocked(continuation.From)));
                }
                return ValueTask.FromResult(result);
            }
        }

        lock (_gate)
        {
            var result = PlanContinueLocked(continuation, null);
            if (result == WorkflowEnqueueResult.Ok)
            {
                ApplyContinueLocked(continuation, now);
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<RunAttribute>>(_runAttributes.TryGetValue(workflowId, out var rows)
                ? [.. rows.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Value, StringComparer.Ordinal)]
                : []);
        }
    }

    /// <summary>
    /// What a continuation does, from committed state and, in a transaction, what it buffered. Throws when the
    /// continuation names a run the old segment is not part of, or a state it does not hold. The caller must hold
    /// the gate.
    /// </summary>
    private WorkflowEnqueueResult PlanContinueLocked(RunContinuation continuation, InMemoryTransaction? transaction)
    {
        var from = continuation.From;
        if (!_workflows.ContainsKey(from))
        {
            return WorkflowEnqueueResult.WorkflowNotFound;
        }
        if (!_runAttributes.TryGetValue(from, out var rows) || !rows.Contains(RunRow(continuation.RunId)))
        {
            throw new ArgumentException($"Workflow {from} is not a segment of run {continuation.RunId}: it has no $run row with the run id.", nameof(continuation));
        }
        if (_continuedIn.ContainsKey(from) || transaction?.HasPendingContinuation(from) == true)
        {
            return WorkflowEnqueueResult.DuplicateWorkflow;
        }
        if (_cancelledWorkflows.Contains(from))
        {
            return WorkflowEnqueueResult.WorkflowCancelled;
        }
        var result = ValidateWorkflowLocked(
            continuation.Segment,
            jobExists: id => _jobs.ContainsKey(id) || transaction?.HasPending(id) == true,
            workflowExists: id => _workflows.ContainsKey(id) || transaction?.HasPendingWorkflow(id) == true,
            isExistingMember: static _ => false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            return result;
        }
        foreach (var address in continuation.States)
        {
            if (!HasStateBlobLocked(from, Convert.ToHexString(address.Span)))
            {
                throw new ArgumentException($"Segment {from} holds no state at address {Convert.ToHexString(address.Span)}.", nameof(continuation));
            }
        }
        return WorkflowEnqueueResult.Ok;
    }

    private static RunAttribute RunRow(Guid runId) => new(RunAttribute.RunKey, runId.ToString("D"));

    /// <summary>Writes a continuation that <see cref="PlanContinueLocked"/> admitted. The caller must hold the gate.</summary>
    private void ApplyContinueLocked(RunContinuation continuation, DateTimeOffset now)
    {
        var (from, segment) = (continuation.From, continuation.Segment.WorkflowId);
        ApplyWorkflowLocked(continuation.Segment, now);
        foreach (var address in continuation.States)
        {
            var key = Convert.ToHexString(address.Span);
            PutStateBlobLocked(segment, key, _stateBlobs[from][key]);
        }
        PutStateBlobLocked(segment, Convert.ToHexString(continuation.OutputAddress.Span), continuation.Output.ToArray());
        IndexRunLocked(segment, [.. continuation.Attributes.Append(RunRow(continuation.RunId)).Distinct()]);

        var left = SignalsOfLocked(from);
        bool Moves(InboxSignal s) => s.ConsumedBy is null && Counts(s.ExpiresAt, now);
        SignalsOfLocked(segment).AddRange(left.Where(Moves).Select(s => s with { WorkflowId = segment }));
        left.RemoveAll(Moves);
        BumpInboxVersionLocked(from);
        BumpInboxVersionLocked(segment);

        _ledger.MoveWorkflow(from, segment);
        _continuedIn[from] = segment;
    }

    /// <summary>The run's current segment from <paramref name="workflowId"/> on: the end of its chain of continuations. The caller must hold the gate.</summary>
    private Guid CurrentSegmentLocked(Guid workflowId)
    {
        while (_continuedIn.TryGetValue(workflowId, out var next))
        {
            workflowId = next;
        }
        return workflowId;
    }

    /// <summary>
    /// Fails the commit when a buffered continuation no longer holds: the old segment's inbox moved since, or it
    /// would now decide otherwise. A SQL store holds the old segment's row lock until the commit. The caller must
    /// hold the gate.
    /// </summary>
    private void ValidatePendingContinuationLocked(PendingContinuation pending)
    {
        var from = pending.Continuation.From;
        if (InboxVersionLocked(from) != pending.InboxVersion)
        {
            throw new InvalidOperationException($"Transactional run continuation commit failed for segment {from}: its inbox changed since the call.");
        }
        WorkflowEnqueueResult result;
        try
        {
            result = PlanContinueLocked(pending.Continuation, null);
        }
        catch (ArgumentException rejected)
        {
            throw new InvalidOperationException($"Transactional run continuation commit failed for segment {from}: {rejected.Message}", rejected);
        }
        if (result != WorkflowEnqueueResult.Ok)
        {
            throw new InvalidOperationException($"Transactional run continuation commit failed for segment {from}: {result}.");
        }
    }

    private void RemoveContinuationLocked(Guid workflowId) => _continuedIn.Remove(workflowId);
}

/// <summary>A run continuation buffered in an <see cref="InMemoryTransaction"/>, with the old segment's inbox version at the call.</summary>
internal sealed record PendingContinuation(RunContinuation Continuation, DateTimeOffset Now, long InboxVersion);
