using System.Data.Common;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>A planted store bug. Each one breaks one run invariant, to prove its check can see it.</summary>
internal enum Sabotage
{
    None,

    /// <summary>A read of a job's output returns the first output any attempt reported, even one the store fenced out.</summary>
    StaleOutputRead,

    /// <summary>An append by a retry (attempt 2 or later) answers that its members exist, and stores nothing.</summary>
    RetryAppendDropped,

    /// <summary>A cancel control answers Applied, and stores nothing.</summary>
    CancelNotStored,

    /// <summary>A wait that holds moves its successor to one second later, so the run polls for its signal.</summary>
    WaitWakesEarly,

    /// <summary>A signal posted while no live wait holds on its key answers Posted, and is not stored.</summary>
    SignalDroppedWithoutHold,

    /// <summary>An output a stale attempt reports after the commit replaces the committed output.</summary>
    OutputOverwritten,

    /// <summary>A post that wakes a waiting successor moves it back to the far future.</summary>
    WakeUndone,

    /// <summary>A wait that claims a signal appends its successor and answers Held, so the claimed signal reaches no node.</summary>
    DecideConsumesAndHolds,

    /// <summary>An append of a fork's branches and join stores every member but the first branch.</summary>
    ForkBranchDropped,

    /// <summary>A handler's read of a fan-out branch's output returns the first output any attempt reported, even one the store fenced out.</summary>
    StaleBranchRead,

    /// <summary>A disable or quarantine control answers Applied, and stores nothing.</summary>
    HoldNotStored,

    /// <summary>A cancel of a scheduled job answers CancelledImmediately, and stores nothing.</summary>
    ScheduledCancelNotStored,

    /// <summary>
    /// A roll-over from a segment that a cancel marked starts the new segment anyway, with the states and output it
    /// names and the run's index rows, and answers Ok.
    /// </summary>
    MarkedSegmentContinues,
}

/// <summary>The one store every process shares: the in-memory store, with at most one planted bug.</summary>
internal sealed class SabotageStore(InMemoryJobStore inner, Sabotage sabotage) : ForwardingStore<InMemoryJobStore>(inner)
{
    private readonly Dictionary<Guid, ReadOnlyMemory<byte>> _firstReported = [];
    private readonly Dictionary<Guid, ReadOnlyMemory<byte>> _overwritten = [];
    private readonly Dictionary<Guid, ControlRow> _phantomControls = [];

    public InMemoryJobStore Truth => Inner;

    public override async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        foreach (var row in batch)
        {
            Reported(row.JobId, row.Outcome, row.Output);
        }
        var results = await base.ReportOutcomesAsync(batch, now, cancellationToken);
        foreach (var row in batch)
        {
            await OverwriteIfStaleAsync(row.JobId, row.Outcome, row.Output, results.First(r => r.JobId == row.JobId).Result);
        }
        return results;
    }

    public override async ValueTask<OutcomeResult> ReportOutcomeAsync(
        Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now, string? failureDetail = null,
        JobTags? addedTags = null, ReadOnlyMemory<byte>? output = null, CancellationToken cancellationToken = default)
    {
        Reported(jobId, outcome, output);
        var result = await base.ReportOutcomeAsync(jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken);
        await OverwriteIfStaleAsync(jobId, outcome, output, result);
        return result;
    }

    public override async ValueTask<ReadOnlyMemory<byte>?> GetJobOutputAsync(Guid jobId, CancellationToken cancellationToken = default)
        => await base.GetJobOutputAsync(jobId, cancellationToken) is { } stored ? await ReadAsync(jobId, stored, cancellationToken) : null;

    public override async ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var read = new Dictionary<Guid, ReadOnlyMemory<byte>>();
        foreach (var (jobId, stored) in await base.GetJobOutputsAsync(jobIds, cancellationToken))
        {
            read[jobId] = await ReadAsync(jobId, stored, cancellationToken);
        }
        return read;
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadAsync(Guid jobId, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
        => _overwritten.TryGetValue(jobId, out var overwritten) ? overwritten
            : sabotage == Sabotage.StaleOutputRead && _firstReported.TryGetValue(jobId, out var first) ? first
            : sabotage == Sabotage.StaleBranchRead && HandlerRecord.Current is not null && _firstReported.TryGetValue(jobId, out var firstOfBranch)
              && await IsBranchAsync(jobId, cancellationToken) ? firstOfBranch
            : stored;

    public override async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
        WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (sabotage == Sabotage.RetryAppendDropped && workflow.IsAppend
            && workflow.Members[0].Parents is [var appender, ..]
            && await Inner.GetJobAsync(appender, cancellationToken) is { Attempt: >= 2 })
        {
            return WorkflowEnqueueResult.DuplicateMember;
        }
        if (sabotage == Sabotage.ForkBranchDropped && workflow.IsAppend && workflow.Members is [var dropped, .., var join]
            && workflow.Members.Count >= 3 && join.Parents.Contains(dropped.JobId))
        {
            workflow = workflow with { Members = [.. workflow.Members.Skip(1).SkipLast(1), join with { Parents = [.. join.Parents.Where(p => p != dropped.JobId)] }] };
        }
        return await base.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken);
    }

    public override async ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
        RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        var result = await base.ContinueRunAsync(continuation, now, transaction, cancellationToken);
        if (sabotage != Sabotage.MarkedSegmentContinues || result != WorkflowEnqueueResult.WorkflowCancelled)
        {
            return result;
        }
        var segment = continuation.Segment.WorkflowId;
        var started = await Inner.StartRunAsync(
            continuation.Segment, now, continuation.OutputAddress, continuation.Output,
            [.. continuation.Attributes, new(RunAttribute.RunKey, continuation.RunId.ToString("D"))], transaction: transaction, cancellationToken: cancellationToken);
        foreach (var address in continuation.States)
        {
            var state = await Inner.GetStateBlobAsync(continuation.From, address, cancellationToken)
                ?? throw new InvalidOperationException($"Segment {continuation.From} holds no state the continuation names.");
            await Inner.PutStateBlobAsync(segment, address, state, transaction, cancellationToken);
        }
        return started;
    }

    public override async ValueTask<ControlApplyResult> ApplyControlAsync(
        NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if ((sabotage == Sabotage.CancelNotStored && control.Verb == ControlVerb.Cancel)
            || (sabotage == Sabotage.HoldNotStored && control.Verb is ControlVerb.Disable or ControlVerb.Quarantine))
        {
            _phantomControls[control.ControlId] = new ControlRow
            {
                ControlId = control.ControlId,
                ScopeKind = control.ScopeKind,
                ScopeKey = control.ScopeKey,
                ScopeValue = control.ScopeValue,
                Verb = control.Verb,
                Capability = control.Capability,
                Actor = control.Actor,
                Reason = control.Reason,
                CreatedAt = now,
                Epoch = await Inner.ReadControlEpochAsync(cancellationToken),
            };
            return ControlApplyResult.Applied;
        }
        return await base.ApplyControlAsync(control, job, now, transaction, cancellationToken);
    }

    public override async ValueTask<CancelResult> CancelJobAsync(Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => sabotage == Sabotage.ScheduledCancelNotStored && await Inner.GetJobAsync(jobId, cancellationToken) is { State: JobState.Scheduled }
            ? CancelResult.CancelledImmediately
            : await base.CancelJobAsync(jobId, actor, now, cancellationToken);

    public override async ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
        => _phantomControls.TryGetValue(controlId, out var phantom) ? phantom : await base.GetControlAsync(controlId, cancellationToken);

    public override async ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var decision = await base.DecideAsync(request, now, cancellationToken);
        if (sabotage == Sabotage.WaitWakesEarly && decision is WaitDecision.Held { Hold.Reason: HoldReason.Wait } held)
        {
            await Inner.RescheduleAsync(held.Hold.SuccessorJobId, now.AddSeconds(1), "sabotage", now, cancellationToken: cancellationToken);
        }
        if (sabotage == Sabotage.DecideConsumesAndHolds && decision is WaitDecision.Claimed)
        {
            await Inner.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = request.WorkflowId, Members = [request.Successor], IsAppend = true }, now, cancellationToken: cancellationToken);
            return new WaitDecision.Held(new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = HoldReason.Wait,
                WaitKey = request.WaitKey,
                Deadline = request.Deadline,
                DecidedAt = now,
            });
        }
        return decision;
    }

    public override async ValueTask<SignalPostResult> PostSignalAsync(
        SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (sabotage == Sabotage.SignalDroppedWithoutHold && (await LiveWaitHoldsAsync(signal, cancellationToken)).Count == 0)
        {
            return SignalPostResult.Posted;
        }
        var result = await base.PostSignalAsync(signal, now, transaction, cancellationToken);
        if (sabotage == Sabotage.WakeUndone && result == SignalPostResult.Posted)
        {
            foreach (var hold in await LiveWaitHoldsAsync(signal, cancellationToken))
            {
                await Inner.RescheduleAsync(hold.SuccessorJobId, DateTimeOffset.MaxValue, "sabotage", now, cancellationToken: cancellationToken);
            }
        }
        return result;
    }

    private async ValueTask<List<RunHold>> LiveWaitHoldsAsync(SignalPost signal, CancellationToken cancellationToken)
    {
        var live = new List<RunHold>();
        foreach (var hold in await Inner.ListHoldsAsync(signal.WorkflowId, cancellationToken))
        {
            if (hold is { Reason: HoldReason.Wait } && hold.WaitKey == signal.WaitKey
                && await Inner.GetJobAsync(hold.SuccessorJobId, cancellationToken) is { State: JobState.Scheduled or JobState.AwaitingParent })
            {
                live.Add(hold);
            }
        }
        return live;
    }

    private async ValueTask<bool> IsBranchAsync(Guid jobId, CancellationToken cancellationToken)
        => await Inner.GetJobAsync(jobId, cancellationToken) is { WireName: AgentSlot.WireName } job
           && JsonSerializer.Deserialize(job.Payload.Span, AgentJson.Default.AgentSlot)!.Branch is not null;

    private void Reported(Guid jobId, JobOutcome outcome, ReadOnlyMemory<byte>? output)
    {
        if (outcome is JobOutcome.Success && output is { } bytes)
        {
            _firstReported.TryAdd(jobId, bytes);
        }
    }

    private async ValueTask OverwriteIfStaleAsync(Guid jobId, JobOutcome outcome, ReadOnlyMemory<byte>? output, OutcomeResult result)
    {
        if (sabotage == Sabotage.OutputOverwritten && result == OutcomeResult.StaleLease && outcome is JobOutcome.Success
            && output is { } bytes && await Inner.GetJobAsync(jobId) is { State: JobState.Succeeded })
        {
            _overwritten[jobId] = bytes;
        }
    }
}
