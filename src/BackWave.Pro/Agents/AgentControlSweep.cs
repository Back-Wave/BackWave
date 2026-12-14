using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

/// <summary>
/// The payload of an <c>agent-control-sweep</c> job: one pass of a control over the runs in its scope. A
/// cancel pass cancels each run. A pass of a run or execution drain wakes the run's waiting slots, so the
/// next one reads the drain at its start and ends the run as drained. The control's apply enqueues the first
/// pass in its own transaction, due at once for a cancel and <see cref="AgentControlSnapshot.MaxAge"/> later
/// for a drain, when every process reads the drain. The first pass enqueues the second at least
/// <see cref="AgentControlSnapshot.MaxAge"/> after it, so a run that started or held while the first pass
/// paged is caught by the second.
/// <para>
/// A resume pass is the one pass of a lifted disable or a released quarantine, which the lift enqueues in its
/// own transaction, due at once. It moves the held slot of every run the control holds to now, so each run
/// resumes once. A run that holds after the lift commits reads the lift itself and resumes, so one pass is enough.
/// </para>
/// </summary>
/// <param name="ControlId">The cancel, drain, disable, or quarantine control.</param>
/// <param name="Pass">1 or 2. A resume pass is pass 1.</param>
/// <param name="Resume">True for a resume pass.</param>
internal sealed record AgentControlSweep(Guid ControlId, int Pass, bool Resume = false)
{
    public const string WireName = "agent-control-sweep";

    private const int PageSize = 100;

    /// <summary>
    /// The first pass of <paramref name="request"/>, with an id derived from the control, or null when the
    /// control needs no sweep.
    /// </summary>
    public static NewJob? First(AgentControlRequest request, string queue, DateTimeOffset now) => request switch
    {
        { Verb: ControlVerb.Cancel } => First(request.ControlId, queue, now),
        { Verb: ControlVerb.Drain, Scope: { Kind: ControlScopeKind.Level, Key: ControlLevels.Run or ControlLevels.Execution } }
            => First(request.ControlId, queue, now + AgentControlSnapshot.MaxAge),
        _ => null,
    };

    /// <summary>The first pass of <paramref name="controlId"/>, due at <paramref name="due"/>, with an id derived from the control.</summary>
    public static NewJob First(Guid controlId, string queue, DateTimeOffset due)
        => new(LineageIds.Derive(controlId, "sweep"), WireName, Payload(new AgentControlSweep(controlId, 1)), queue, due);

    /// <summary>The resume pass of the lift of <paramref name="controlId"/>, due at <paramref name="now"/>, with an id derived from the control.</summary>
    public static NewJob ResumePass(Guid controlId, string queue, DateTimeOffset now)
        => new(LineageIds.Derive(controlId, "resume"), WireName, Payload(new AgentControlSweep(controlId, 1, Resume: true)), queue, now);

    /// <summary>
    /// A resume pass, with id <paramref name="passId"/>, of the runs that budget hold <paramref name="holdId"/>
    /// holds, due at <paramref name="now"/>. A budget may be freed again for the runs held since an earlier pass,
    /// so each pass that is not covered by one still waiting to start takes an id of its own.
    /// </summary>
    public static NewJob BudgetResume(Guid holdId, Guid passId, string queue, DateTimeOffset now)
        => new(passId, WireName, Payload(new AgentControlSweep(holdId, 1, Resume: true)), queue, now);

    public static byte[] Payload(AgentControlSweep sweep) => JsonSerializer.SerializeToUtf8Bytes(sweep, AgentJson.Default.AgentControlSweep);

    /// <summary>
    /// Sweeps the control's scope, unless the control was lifted. A cancel cancels every run in the scope and every
    /// child run below one, or the slot of an execution, the slot after it, and the same for each rerun of it, and
    /// the child run that the execution's slot, the slot after it, or the slot before it started, with every run
    /// below it: a run cancel marks the run's workflow
    /// and cancels each member that has not ended, a waiting successor too. A drain moves every waiting slot of
    /// the run, or the slot the run is at from the execution on, to now. A resume pass resumes the runs the
    /// lifted control holds.
    /// </summary>
    public async Task RunAsync(JobContext context, AgentCatalog catalog, ILogger logger, CancellationToken cancellationToken)
    {
        var queue = catalog.Queue;
        var store = context.Store ?? throw new InvalidOperationException("A control sweep runs only on a handler-execution context.");
        var clock = context.Clock ?? TimeProvider.System;
        var @operator = new BackWaveOperator(store, clock);
        var row = await ((IAgentControlStore)store).GetControlAsync(ControlId, cancellationToken).ConfigureAwait(false);
        if (Resume)
        {
            await ResumeAsync(@operator, row?.LiftedBy ?? WireName, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (row is not { LiftedAt: null } control)
        {
            return;
        }

        var scope = AgentControlScope.Of(control);
        if (scope.IndexRow is not { } index)
        {
            var execution = Guid.Parse(scope.Value);
            if (control.Verb == ControlVerb.Drain)
            {
                if (await store.GetJobAsync(execution, cancellationToken).ConfigureAwait(false) is { WorkflowId: { } workflowId })
                {
                    await WakeAsync(@operator, workflowId, execution, control.Actor, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                for (var slot = execution; await store.GetJobAsync(slot, cancellationToken).ConfigureAwait(false) is not null; slot = LineageIds.Rerun(slot))
                {
                    await @operator.CancelJobAsync(slot, control.Actor, cancellationToken: cancellationToken).ConfigureAwait(false);
                    await @operator.CancelJobAsync(LineageIds.Derive(slot, LineageIds.Next), control.Actor, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                foreach (var child in await ChildrenOfAsync(store, execution, cancellationToken).ConfigureAwait(false))
                {
                    await CancelWithDescendantsAsync(@operator, catalog, logger, child, control.Actor, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        else
        {
            Guid? after = null;
            while (await ((IRunIndexStore)store).FindRunsAsync(index.Key, index.Value, after, PageSize, cancellationToken).ConfigureAwait(false)
                   is { Count: > 0 } page)
            {
                foreach (var run in page)
                {
                    if (control.Verb == ControlVerb.Drain)
                    {
                        await WakeAsync(@operator, run, null, control.Actor, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await CancelWithDescendantsAsync(@operator, catalog, logger, run, control.Actor, cancellationToken).ConfigureAwait(false);
                    }
                }
                after = page[^1];
            }
        }

        if (Pass == 1)
        {
            var now = clock.GetUtcNow();
            var due = (now > control.CreatedAt ? now : control.CreatedAt) + AgentControlSnapshot.MaxAge;
            await store.EnqueueAsync(
                new NewJob(LineageIds.Derive(context.JobId, "second"), WireName, Payload(this with { Pass = 2 }), queue, due), now,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancels <paramref name="run"/> and every child run below it, which the run index finds by the run's id
    /// under <c>$ancestor</c>, then reports the run's end to the run above it, when it is a child run. A report
    /// that fails is logged and left to the child's watch, so the sweep goes on to the next run.
    /// </summary>
    private static async ValueTask CancelWithDescendantsAsync(
        BackWaveOperator @operator, AgentCatalog catalog, ILogger logger, Guid run, string actor, CancellationToken cancellationToken)
    {
        await @operator.CancelWorkflowAsync(run, actor, cancellationToken: cancellationToken).ConfigureAwait(false);
        Guid? after = null;
        while (await ((IRunIndexStore)@operator.Store).FindRunsAsync(ReservedKeys.Ancestor, run.ToString("D"), after, PageSize, cancellationToken)
                   .ConfigureAwait(false) is { Count: > 0 } page)
        {
            foreach (var descendant in page)
            {
                await @operator.CancelWorkflowAsync(descendant, actor, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            after = page[^1];
        }
        try
        {
            await ChildReports.PostAsync(@operator.Store, catalog, run, @operator.Clock, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            AgentLog.ChildReportFailed(logger, exception, run);
        }
    }

    /// <summary>
    /// The child runs that exist and that agent slot <paramref name="execution"/>, the slot after it, or the slot
    /// before it started: the waiting execution of a parent is its start slot or the slot after that.
    /// </summary>
    private static async ValueTask<IReadOnlyList<Guid>> ChildrenOfAsync(IJobStore store, Guid execution, CancellationToken cancellationToken)
    {
        if (await store.GetJobAsync(execution, cancellationToken).ConfigureAwait(false) is not { WireName: AgentSlot.WireName } job)
        {
            return [];
        }
        var before = JsonSerializer.Deserialize(job.Payload.Span, AgentJson.Default.AgentSlot)!.Parent;
        var children = new List<Guid>();
        foreach (var slot in new[] { execution, LineageIds.Derive(execution, LineageIds.Next), before }.OfType<Guid>())
        {
            var child = ChildReports.ChildRunId(slot);
            if (await store.GetWorkflowAsync(child, cancellationToken).ConfigureAwait(false) is not null)
            {
                children.Add(child);
            }
        }
        return children;
    }

    /// <summary>Moves to now the held slot of every run that the control holds.</summary>
    private async ValueTask ResumeAsync(BackWaveOperator @operator, string actor, CancellationToken cancellationToken)
    {
        var inbox = (ISignalInboxStore)@operator.Store;
        Guid? after = null;
        while (await inbox.FindControlHoldsAsync(ControlId, @operator.Clock.GetUtcNow(), after, PageSize, cancellationToken).ConfigureAwait(false)
               is { Count: > 0 } page)
        {
            foreach (var hold in page)
            {
                var now = @operator.Clock.GetUtcNow();
                await @operator.RescheduleAsync(hold.SuccessorJobId, now, actor, now: now, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            after = page[^1].DecidingSlotId;
        }
    }

    /// <summary>
    /// Moves to now every slot of <paramref name="workflowId"/> that waits for a later due time, or, for an
    /// execution, the slot the run is at from it on. A slot that already runs or ended is left alone.
    /// </summary>
    private static async ValueTask WakeAsync(
        BackWaveOperator @operator, Guid workflowId, Guid? execution, string actor, CancellationToken cancellationToken)
    {
        if (await @operator.Store.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false) is not { } graph)
        {
            return;
        }
        var now = @operator.Clock.GetUtcNow();
        IEnumerable<JobRecord> members = graph.Members;
        if (execution is { } named)
        {
            members = await ContinuationAsync(@operator.Store, graph, named, cancellationToken).ConfigureAwait(false) is { } live ? [live] : [];
        }
        foreach (var member in members)
        {
            if (member.State is JobState.Scheduled or JobState.AwaitingParent && member.DueTime > now)
            {
                await @operator.RescheduleAsync(member.JobId, now, actor, now: now, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The slot the run is at from <paramref name="named"/> on: <paramref name="named"/> itself while it has
    /// not ended, or else the slot after it, past every slot that only passed the run through
    /// (<see cref="AgentRuns.PassesThrough"/>). Null when the run did not go on from it.
    /// </summary>
    private static async ValueTask<JobRecord?> ContinuationAsync(IJobStore store, WorkflowGraph graph, Guid named, CancellationToken cancellationToken)
    {
        var members = graph.Members.ToDictionary(m => m.JobId);
        var slot = members.GetValueOrDefault(named);
        while (slot is { } ended && ended.State.IsTerminal())
        {
            if (ended.JobId != named
                && !AgentRuns.PassesThrough(await AgentSlotRunner.ReadOutputAsync(store, ended, cancellationToken).ConfigureAwait(false)))
            {
                return null;
            }
            slot = members.GetValueOrDefault(LineageIds.Derive(ended.JobId, LineageIds.Next));
        }
        return slot;
    }
}
