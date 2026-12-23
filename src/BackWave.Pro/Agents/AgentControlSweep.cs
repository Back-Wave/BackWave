using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

/// <summary>
/// The payload of an <c>agent-control-sweep</c> job: one pass of a control over the runs in its scope. A
/// cancel pass cancels each run, or for an execution, each slot that stands for it and each branch of a fan-out
/// whose join it stands for. A pass of a run or execution drain wakes the run's waiting slots, so the
/// next one reads the drain at its start and ends the run as drained. The control's apply enqueues the first
/// pass in its own transaction, due at once for a cancel and <see cref="AgentControlSnapshot.MaxAge"/> later
/// for a drain, when every process reads the drain. The first pass enqueues the second at least
/// <see cref="AgentControlSnapshot.MaxAge"/> after it, so a run that started or held while the first pass
/// paged is caught by the second.
/// <para>
/// A cancel pass checks the cancel in the same write as each mark of a segment and each cancel of a slot, so after
/// the lift it marks no segment. A marked segment refuses every append and signal, and an attempt can fail between
/// a mark and the cancels of the segment's live slots. So a pass walks its whole scope also after the lift and
/// cancels the live slots of each marked segment. A pass that finds the cancel lifted, at its start or at a mark or a
/// slot cancel it would make, enqueues no second pass.
/// </para>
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

    /// <summary>Why an operator never cancels or moves a sweep, as the cancel refusal shows it.</summary>
    public const string OperatorRefusal =
        "An agent control sweep is never cancelled or moved on its own: it carries out a Cancel, a Drain, or the lift of " +
        "a control. To change what it does, lift or end its control with AgentOperator.LiftControlAsync or " +
        "AgentOperator.EndControlAsync, which record the change in the governance audit trail.";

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
    /// Sweeps the control's scope. After the lift of a drain it wakes no slot, and after the lift of a cancel it only
    /// cancels the live slots of the segments already marked.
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
            await ResumeAsync(@operator, catalog, row?.LiftedBy ?? WireName, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (row is not { } control || control is { LiftedAt: not null, Verb: not ControlVerb.Cancel })
        {
            return;
        }

        var ended = control.LiftedAt is not null;
        var scope = AgentControlScope.Of(control);
        if (scope.IndexRow is not { } index)
        {
            var execution = Guid.Parse(scope.Value);
            if (await store.GetJobAsync(execution, cancellationToken).ConfigureAwait(false) is { WorkflowId: { } workflowId }
                && (await RunSegments.RunOfAsync(store, workflowId, cancellationToken).ConfigureAwait(false) ?? workflowId) is var run
                && AgentControlRules.ActsOnRun(control, run))
            {
                var slots = await LineagesAsync(store, run, workflowId, execution, cancellationToken).ConfigureAwait(false);
                if (control.Verb == ControlVerb.Drain)
                {
                    if (!await WakeAsync(
                            @operator, slots.Where(s => s.Lineage.Executions.Contains(execution) || s.Lineage.AfterAWait.Contains(execution)).Select(s => s.Member),
                            control.Actor, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                else
                {
                    var named = slots.FirstOrDefault(s => s.Member.JobId == execution).Lineage;
                    var standing = slots
                        .Where(s => s.Lineage.Executions.Contains(execution) || (named is not null && AgentControlRules.CancelsBranch(named, s.Lineage)))
                        .ToList();
                    foreach (var (slot, _) in standing.Where(s => !s.Member.State.IsTerminal()))
                    {
                        ended |= await ((IAgentControlStore)store).CancelJobWhileActiveAsync(ControlId, slot.JobId, control.Actor, clock.GetUtcNow(), cancellationToken)
                            .ConfigureAwait(false) == ControlCancelResult.ControlEnded;
                    }
                    var started = standing.Select(s => ChildReports.ChildRunId(s.Lineage.Original));
                    foreach (var child in await ExistingChildrenAsync(store, control.ChildRunId is { } awaited ? started.Append(awaited) : started, cancellationToken)
                                 .ConfigureAwait(false))
                    {
                        ended |= await CancelWithDescendantsAsync(@operator, catalog, logger, child, control.Actor, cancellationToken).ConfigureAwait(false);
                    }
                }
                catalog.Marks.MarkIfRoom(run);
            }
        }
        else
        {
            Guid? after = null;
            var cancelled = new HashSet<Guid>();
            while (await ((IRunIndexStore)store).FindRunsAsync(index.Key, index.Value, after, PageSize, cancellationToken).ConfigureAwait(false)
                   is { Count: > 0 } page)
            {
                foreach (var segment in page)
                {
                    if (control.Verb == ControlVerb.Drain)
                    {
                        if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph)
                        {
                            continue;
                        }
                        var draining = await WakeAsync(@operator, graph.Members, control.Actor, cancellationToken).ConfigureAwait(false);
                        if (AgentRuns.Root(graph) is (_, { } seed))
                        {
                            catalog.Marks.MarkIfRoom(seed.RunId);
                        }
                        if (!draining)
                        {
                            return;
                        }
                    }
                    else
                    {
                        var run = await RunSegments.RunOfAsync(store, segment, cancellationToken).ConfigureAwait(false) ?? segment;
                        if (cancelled.Add(run))
                        {
                            ended |= await CancelWithDescendantsAsync(@operator, catalog, logger, run, control.Actor, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                after = page[^1];
            }
        }

        if (Pass == 1 && !ended)
        {
            var now = clock.GetUtcNow();
            var due = (now > control.CreatedAt ? now : control.CreatedAt) + AgentControlSnapshot.MaxAge;
            await store.EnqueueAsync(
                new NewJob(LineageIds.Derive(context.JobId, "second"), WireName, Payload(this with { Pass = 2 }), queue, due), now,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancels every segment of <paramref name="run"/> and every child run below it, which the run index finds by
    /// the run's id under <c>$ancestor</c>. Then it reports the run's end to the run above it, when it is a child run
    /// that ended. A report that fails is logged and left to the child's watch, so the sweep goes on to the next run.
    /// True when a mark found the cancel lifted.
    /// </summary>
    private async ValueTask<bool> CancelWithDescendantsAsync(
        BackWaveOperator @operator, AgentCatalog catalog, ILogger logger, Guid run, string actor, CancellationToken cancellationToken)
    {
        var segments = await RunSegments.OfAsync(@operator.Store, run, cancellationToken).ConfigureAwait(false);
        var ended = await CancelWhileActiveAsync(@operator, segments, actor, cancellationToken).ConfigureAwait(false);
        catalog.Marks.MarkIfRoom(run);
        Guid? after = null;
        while (await ((IRunIndexStore)@operator.Store).FindRunsAsync(ReservedKeys.Ancestor, run.ToString("D"), after, PageSize, cancellationToken)
                   .ConfigureAwait(false) is { Count: > 0 } page)
        {
            ended |= await CancelWhileActiveAsync(@operator, page, actor, cancellationToken).ConfigureAwait(false);
            foreach (var segment in page)
            {
                catalog.Marks.MarkIfRoom(await RunSegments.RunOfAsync(@operator.Store, segment, cancellationToken).ConfigureAwait(false) ?? segment);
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
        return ended;
    }

    /// <summary>
    /// Marks each of <paramref name="workflows"/> while the cancel is active and cancels the live slots of each one
    /// that is marked, also by a mark before the lift. True when a mark found the cancel lifted.
    /// </summary>
    private async ValueTask<bool> CancelWhileActiveAsync(
        BackWaveOperator @operator, IEnumerable<Guid> workflows, string actor, CancellationToken cancellationToken)
    {
        var ended = false;
        foreach (var workflow in workflows)
        {
            ended |= await @operator.MarkWhileActiveThenCancelAsync(ControlId, workflow, actor, cancellationToken).ConfigureAwait(false)
                == ControlCancelResult.ControlEnded;
        }
        return ended;
    }

    /// <summary>The runs of <paramref name="candidates"/> that have a segment the run index finds.</summary>
    private static async ValueTask<IReadOnlyList<Guid>> ExistingChildrenAsync(IJobStore store, IEnumerable<Guid> candidates, CancellationToken cancellationToken)
    {
        var children = new List<Guid>();
        foreach (var child in candidates.Distinct())
        {
            if (await RunSegments.ExistsAsync(store, child, cancellationToken).ConfigureAwait(false))
            {
                children.Add(child);
            }
        }
        return children;
    }

    /// <summary>Moves to now the held slot of every run that the control holds.</summary>
    private async ValueTask ResumeAsync(BackWaveOperator @operator, AgentCatalog catalog, string actor, CancellationToken cancellationToken)
    {
        var inbox = (ISignalInboxStore)@operator.Store;
        Guid? after = null;
        while (await inbox.FindControlHoldsAsync(ControlId, @operator.Clock.GetUtcNow(), after, PageSize, cancellationToken).ConfigureAwait(false)
               is { Count: > 0 } page)
        {
            foreach (var hold in page)
            {
                var now = @operator.Clock.GetUtcNow();
                await @operator.Store.RescheduleAsync(hold.SuccessorJobId, now, actor, now, cancellationToken: cancellationToken).ConfigureAwait(false);
                catalog.Marks.MarkIfRoom(await RunSegments.RunOfAsync(@operator.Store, hold.WorkflowId, cancellationToken).ConfigureAwait(false) ?? hold.WorkflowId);
            }
            after = page[^1].DecidingSlotId;
        }
    }

    /// <summary>
    /// Moves to now each of <paramref name="members"/> that waits for a later due time, each only while the drain is
    /// still active, checked in the same write. False when the drain was lifted, which ends the sweep.
    /// </summary>
    private async ValueTask<bool> WakeAsync(
        BackWaveOperator @operator, IEnumerable<JobRecord> members, string actor, CancellationToken cancellationToken)
    {
        var now = @operator.Clock.GetUtcNow();
        foreach (var member in members)
        {
            if (member.State is JobState.Scheduled or JobState.AwaitingParent && member.DueTime > now
                && await ((IAgentControlStore)@operator.Store).WakeWhileActiveAsync(ControlId, member.JobId, actor, now, cancellationToken)
                    .ConfigureAwait(false) == ControlWakeResult.ControlEnded)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Every agent slot, ended ones too, with its <see cref="SlotLineage"/>, of segment <paramref name="workflowId"/>
    /// of <paramref name="run"/> and of each segment the run rolled over into after it, up to the first that has no
    /// slot whose lineage holds <paramref name="execution"/>: a lineage reaches an earlier segment only through its
    /// roll-over slot.
    /// </summary>
    private static async ValueTask<IReadOnlyList<(JobRecord Member, SlotLineage Lineage)>> LineagesAsync(
        IJobStore store, Guid run, Guid workflowId, Guid execution, CancellationToken cancellationToken)
    {
        var segments = await RunSegments.OfAsync(store, run, cancellationToken).ConfigureAwait(false);
        var slots = new List<(JobRecord, SlotLineage)>();
        foreach (var segment in segments.Contains(workflowId) ? segments.SkipWhile(s => s != workflowId) : [workflowId])
        {
            if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph)
            {
                break;
            }
            var reached = false;
            foreach (var member in graph.Members.Where(m => m.WireName == AgentSlot.WireName))
            {
                var lineage = await AgentSlotRunner.LineageAsync(store, member.JobId, Slot(member), member.State, cancellationToken).ConfigureAwait(false);
                reached |= lineage.Executions.Contains(execution) || lineage.AfterAWait.Contains(execution);
                slots.Add((member, lineage));
            }
            if (!reached)
            {
                break;
            }
        }
        return slots;
    }

    private static AgentSlot Slot(JobRecord member) => JsonSerializer.Deserialize(member.Payload.Span, AgentJson.Default.AgentSlot)!;
}
