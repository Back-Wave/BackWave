using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

/// <summary>
/// Runs one <c>agent-slot</c> attempt. A node slot reads its committed route, runs the node, puts the new
/// states, sets the output to their addresses, and appends its successor when the run goes on. A pass-through
/// slot appends the branches and the join of a committed fan-out, or the successor of a committed delay. A
/// waiting slot asks the signal inbox for its decision, checks and records the sender of a signal it claimed
/// when the app set a sender check, denies the signal and decides again when the check refuses it, and runs
/// the suspended node again with the signal or the timeout, or holds. Before a slot does any of this, it reads
/// the controls, from the store when it runs before the due time its parent set: a cancel or a drain ends the
/// run there, and a revoke reaches the node through its context. A sender check reads the controls fresh
/// again after the claim, so a control committed since the slot started ends or holds the run before the
/// check. With no sender check, nothing is read after the claim, and the node runs on the controls the slot
/// read at its start, at most <see cref="AgentControlSnapshot.MaxAge"/> old, as at any node start. The root
/// slot first writes the run's RunStarted governance record, which the start wrote unless it failed after the
/// run was stored. A rerun slot does the work of the execution it reruns when that execution ended other than in
/// success, under the controls of that execution too, and nothing otherwise; it records how that execution
/// ended, and whether the node ran, once the controls let the node run or ended the run. A slot whose parent's
/// committed output ended the run, or does not carry it on to this slot, does nothing. A start slot starts the
/// child run its parent's node asked for, unless an earlier attempt did or the controls refuse it, and then waits
/// for the child's end as a waiting slot does, with no sender check. The slot after the one that ended a child run
/// reports the child's end to the run above it. Once the controls and the limits let a slot do its work, it locates
/// each node the work names in the deployed agent, through its moves. A slot whose work names a node the agent lacks
/// does none of the work: when an earlier version of the agent routed the run there, it fails the run at once; when a
/// later version did, the attempt throws so that a host of that version takes the retry; and when the same version
/// did, or the route records none, the attempt throws so that a host with the node can take the retry, and the
/// slot's last attempt fails the run. The fenced outcome write that follows decides which attempt's output counts.
/// </summary>
internal sealed partial class AgentSlotRunner(AgentCatalog catalog, ILogger<AgentSlotRunner> logger)
{
    /// <summary>Runs the attempt. When it fails and its run is a child run, it first enqueues a probe of the child's end.</summary>
    public async Task RunAsync(IServiceProvider services, AgentSlot slot, JobContext context, CancellationToken cancellationToken)
    {
        try
        {
            await RunSlotAsync(services, slot, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && context.Store is { } store)
        {
            try
            {
                var seed = JsonSerializer.Deserialize(AgentSlot.RawSeed(context.Payload!.Value), AgentJson.Default.AgentSeed)!;
                await ProbeChildEndAsync(store, seed, context, (context.Clock ?? TimeProvider.System).GetUtcNow()).ConfigureAwait(false);
            }
            catch (Exception probe)
            {
                AgentLog.ChildEndProbeFailed(logger, probe, context.JobId);
            }
            throw;
        }
    }

    private async Task RunSlotAsync(IServiceProvider services, AgentSlot slot, JobContext context, CancellationToken cancellationToken)
    {
        var store = context.Store ?? throw new InvalidOperationException("An agent slot runs only on a handler-execution context.");
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        var workflowId = context.WorkflowId ?? throw new InvalidOperationException($"Agent slot {context.JobId} is not a workflow member.");
        var clock = context.Clock ?? TimeProvider.System;

        var rawSeed = AgentSlot.RawSeed(context.Payload!.Value);
        var seed = JsonSerializer.Deserialize(rawSeed, AgentJson.Default.AgentSeed)!;
        context.OnOutcomeApplied = () => catalog.Marks.MarkIfRoom(seed.RunId);
        MarkRunWhoseDelayOrDeadlineMayHavePassed(seed.RunId);
        var agent = catalog.Find(seed.Definition);
        var tags = AgentRuns.Tags(seed);

        SlotOutput? parentOutput = null;
        if (slot.Continues is { } continues)
        {
            parentOutput = await ReadOutputAtAsync(blobs, seed, workflowId, continues, cancellationToken).ConfigureAwait(false);
        }
        else if (slot.Parent is { } parent)
        {
            var read = await context.GetDependencyOutputAsync(parent.ToString("D"), AgentJson.Default.SlotOutput, cancellationToken)
                .ConfigureAwait(false);
            parentOutput = read.HasOutput ? read.Output : null;
        }

        if (slot.Parent is null)
        {
            var audit = store as IGovernanceAuditStore ?? throw AgentCatalog.MissingCapability(store);
            await audit.AppendGovernanceRecordsAsync([AgentGovernance.RunStarted(seed)], clock.GetUtcNow(), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        var lineage = await LineageAsync(store, context.JobId, slot, JobState.Leased, cancellationToken).ConfigureAwait(false);
        var resumed = lineage.Resumes.FirstOrDefault(h => h.Slot.Reruns is not null);
        var rerun = resumed.Slot?.Reruns is [.., var of] ? new RerunLink(resumed.Id, of) : SlotOutput.RerunAfter(parentOutput);
        JobRecord? rerunOf = null;
        if (rerun is not null)
        {
            rerunOf = await store.GetJobAsync(rerun.Of, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Agent run {seed.RunId}: the execution {rerun.Of} that rerun slot {rerun.Slot} reruns does not exist.");
        }

        var resolved = AgentRuns.Resolve(context.JobId, slot, seed, agent.Definition.StartNode, parentOutput, rerunOf?.State);
        var work = AgentRuns.At(resolved, clock.GetUtcNow());
        var releasesAgain = resolved is SlotWork.RunNode && work is SlotWork.Release;
        if (work is SlotWork.Report)
        {
            await ChildReports.PostAsync(store, catalog, seed.RunId, clock, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (work is SlotWork.RollOver rollOver)
        {
            await RollOverAsync(store, seed, rawSeed, tags, workflowId, context, slot.Parent!.Value, rollOver.Resume, clock, cancellationToken).ConfigureAwait(false);
            return;
        }
        var segmentStart = SlotOutput.SegmentStartAfter(parentOutput);
        IReadOnlyList<BranchTip>? branches = null;
        if (work is SlotWork.RunNode { JoinOf: { } forkId, Branches: { } names })
        {
            branches = await ReadBranchTipsAsync(store, seed, forkId, names, cancellationToken).ConfigureAwait(false);
        }
        var nodesBefore = branches is null
            ? (parentOutput?.Nodes ?? 0) + (resolved is SlotWork.RunNode && slot.Reruns is { } reruns ? reruns.Count : 0)
            : ((parentOutput as SlotOutput.Paused)?.Resume ?? parentOutput)!.Nodes + branches.Count(b => AgentRuns.RanNode(b.Slot, b.Output))
                + lineage.Reruns;
        if (branches?.FirstOrDefault(b => !b.Slot.State.IsTerminal()) is { } first)
        {
            var heldBy = first.HeldBy
                ?? throw new InvalidOperationException($"Agent run {seed.RunId}: fan-out branch '{first.Name}' ({first.Slot.JobId}) has not ended, and no control held it.");
            context.SetOutput(AgentRuns.Paused(heldBy.Reason, heldBy.ControlId, slot, parentOutput, nodesBefore), AgentJson.Default.SlotOutput);
            var joinsAt = clock.GetUtcNow();
            await AppendAsync(
                store, seed, workflowId, context, [AgentRuns.JoinAfter(context.JobId, first.Slot.JobId, rawSeed, catalog.Queue, tags, joinsAt)],
                joinsAt, cancellationToken).ConfigureAwait(false);
            return;
        }
        var budgetFits = BudgetFitsOf(store, agent, seed, workflowId, work);
        var version = agent.Definition.Version;
        IReadOnlyList<string> revoked = [];
        var drainsAfter = false;
        ControlSet? controls = null;
        ControlSubject? subject = null;
        WaitDecision? decided = null;
        if (work is not SlotWork.NoOp)
        {
            var dueAt = parentOutput switch
            {
                SlotOutput.Held held => held.Deadline ?? AgentRuns.NeverDue,
                SlotOutput.AwaitingApproval asked => asked.Deadline,
                SlotOutput.Released released => released.Until,
                SlotOutput.Paused => AgentRuns.NeverDue,
                _ => (DateTimeOffset?)null,
            };
            controls = await AgentControlSnapshot.For((IAgentControlStore)store).ReadAsync(clock, fresh: dueAt > clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            subject = await SubjectAsync(store, seed, context.JobId, lineage, controls.Active, cancellationToken).ConfigureAwait(false);
            var decision = AgentControlRules.Decide(ControlPoint.NodeStart, subject, controls.Active);
            if (AgentRuns.EndOf(decision) is { } end)
            {
                await ResolveRerunAsync(store, seed, workflowId, rerun, rerunOf, ran: false, clock, cancellationToken).ConfigureAwait(false);
                await EndAsync(store, seed, rawSeed, tags, workflowId, context, new SlotOutput.Ended(end, decision.Reasons, nodesBefore), clock, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            if (BudgetRules.Exceeded(agent.Limits, work, nodesBefore, seed.StartedAt, clock.GetUtcNow()) is { } exceeded)
            {
                await ResolveRerunAsync(store, seed, workflowId, rerun, rerunOf, ran: false, clock, cancellationToken).ConfigureAwait(false);
                await EndAsync(
                    store, seed, rawSeed, tags, workflowId, context, new SlotOutput.Ended(RunEnd.LimitExceeded, [exceeded], nodesBefore), clock,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            if (AgentRuns.HoldKeepsListedIds(work) && AgentControlRules.HoldOf(ControlPoint.NodeStart, subject, controls.Active) is { } holding)
            {
                decided = await ((ISignalInboxStore)store).HoldAsync(HoldFor(holding.Reason, holding.ControlId), clock.GetUtcNow(), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (work is not SlotWork.Wait && context.Attempt > 1)
            {
                var holds = await ((ISignalInboxStore)store).ListHoldsAsync(workflowId, cancellationToken).ConfigureAwait(false);
                decided = holds.FirstOrDefault(h => h.DecidingSlotId == context.JobId) is { } earlier ? new WaitDecision.Held(earlier) : null;
            }
            if (await HeldAsync(store, seed, slot, parentOutput, context, decided, clock, nodesBefore, budgetFits, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            revoked = decision.Revoked;
            drainsAfter = AgentControlRules.DrainsAfter(context.JobId, seed.RunId, controls.Active);
        }
        work = AgentRuns.Place(work, agent.Definition, AgentRuns.RoutedBy(parentOutput), context.Attempt, context.MaxAttempts);
        if (!releasesAgain || work is SlotWork.Refuse)
        {
            await ResolveRerunAsync(store, seed, workflowId, rerun, rerunOf, ran: work is not (SlotWork.NoOp or SlotWork.Refuse), clock, cancellationToken)
                .ConfigureAwait(false);
        }

        if (work is SlotWork.StartChild start)
        {
            switch (await StartChildAsync(services, store, blobs, seed, workflowId, start.Child, lineage, clock, cancellationToken).ConfigureAwait(false))
            {
                case ChildStart.Held held:
                    var hold = await ((ISignalInboxStore)store).HoldAsync(HoldFor(held.Reason, held.ControlId), clock.GetUtcNow(), cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (!await HeldAsync(store, seed, slot, parentOutput, context, hold, clock, nodesBefore, null, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException($"Agent run {seed.RunId}: holding start slot {context.JobId} returned {hold.GetType().Name}.");
                    }
                    return;
                case ChildStart.Refused refused:
                    var child = new ChildEnd(
                        ChildReports.ChildRunId(lineage.Original), ChildEndKind.Cancelled, refused.Reason, ReadOnlyMemory<byte>.Empty, null,
                        catalog.Find(start.Child.Definition).StateType.FullName);
                    var afterRefusal = await RunNodeAsync(
                        services, agent, blobs, seed, workflowId, context, start.Then, null, revoked, clock, cancellationToken, child: child)
                        .ConfigureAwait(false);
                    await CommitAndContinueAsync(
                        store, blobs, seed, rawSeed, tags, workflowId, context, start.Then.Node, start.Then.State, afterRefusal, nodesBefore + 1, segmentStart, clock,
                        cancellationToken).ConfigureAwait(false);
                    return;
            }
            work = AgentRuns.WaitFor(lineage, start);
        }

        switch (work)
        {
            case SlotWork.NoOp:
                return;
            case SlotWork.Refuse refuse when slot.Branch is not null:
                await CommitAsync(
                    blobs, seed, workflowId, context, refuse.Node, refuse.State, new NodeStep.Fail(refuse.Reason) { Refused = true }, nodesBefore, segmentStart,
                    version, cancellationToken).ConfigureAwait(false);
                return;
            case SlotWork.Refuse refuse:
                await CommitAndContinueAsync(
                    store, blobs, seed, rawSeed, tags, workflowId, context, refuse.Node, refuse.State, new NodeStep.Fail(refuse.Reason) { Refused = true },
                    nodesBefore, segmentStart, clock, cancellationToken).ConfigureAwait(false);
                return;
            case SlotWork.Fork fork:
                context.SetOutput(new SlotOutput.Forked(fork.Branches, fork.Then) { Nodes = nodesBefore, SegmentStart = segmentStart, RoutedBy = version }, AgentJson.Default.SlotOutput);
                var forkedAt = clock.GetUtcNow();
                await AppendAsync(
                    store, seed, workflowId, context, AgentRuns.ForkMembers(context.JobId, fork.Branches, rawSeed, catalog.Queue, tags, forkedAt), forkedAt,
                    cancellationToken).ConfigureAwait(false);
                return;
            case SlotWork.Release release:
                context.SetOutput(
                    new SlotOutput.Released(release.Until, release.Then)
                    {
                        Nodes = nodesBefore, SegmentStart = segmentStart, RoutedBy = version, Rerun = releasesAgain ? rerun : null,
                    },
                    AgentJson.Default.SlotOutput);
                await AppendAsync(
                    store, seed, workflowId, context,
                    [AgentRuns.Successor(context.JobId, rawSeed, catalog.Queue, tags, drainsAfter ? clock.GetUtcNow() : release.Until)], clock.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);
                return;
            case SlotWork.Wait wait:
                var inbox = (ISignalInboxStore)store;
                var decision = decided ?? await DecideAsync().ConfigureAwait(false);
                var waitsOnChild = ChildReports.ChildOf(wait.WaitKey);
                while (decision is WaitDecision.Claimed taken && waitsOnChild is null && catalog.CheckSignal is { } check)
                {
                    var sender = await CheckSenderAsync(check, store, seed, workflowId, context, taken.Signal, subject!, clock, cancellationToken)
                        .ConfigureAwait(false);
                    if (sender is SenderCheck.Ended ended)
                    {
                        await EndAsync(store, seed, rawSeed, tags, workflowId, context, new SlotOutput.Ended(ended.End, ended.Reasons, nodesBefore), clock, cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }
                    if (sender is SenderCheck.Held heldBy)
                    {
                        var hold = await inbox.HoldAsync(HoldFor(heldBy.Reason, heldBy.ControlId), clock.GetUtcNow(), cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                        if (!await HeldAsync(store, seed, slot, parentOutput, context, hold, clock, nodesBefore, null, cancellationToken).ConfigureAwait(false))
                        {
                            throw new InvalidOperationException($"Agent run {seed.RunId}: holding waiting slot {context.JobId} returned {hold.GetType().Name}.");
                        }
                        return;
                    }
                    if (sender is SenderCheck.Allowed)
                    {
                        break;
                    }
                    var denied = await inbox.DenySignalAsync(workflowId, context.JobId, taken.Signal.SignalId, clock.GetUtcNow(), cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (denied != SignalDenyResult.Denied)
                    {
                        throw new InvalidOperationException(
                            $"Agent run {seed.RunId}: denying signal {taken.Signal.SignalId} of waiting slot {context.JobId} returned {denied}.");
                    }
                    decision = await DecideAsync().ConfigureAwait(false);
                }
                if (await HeldAsync(store, seed, slot, parentOutput, context, decision, clock, nodesBefore, null, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                AgentWake? wake;
                ChildEnd? childEnd = null;
                switch (decision)
                {
                    case WaitDecision.Claimed claimed when waitsOnChild is { } child:
                        wake = null;
                        childEnd = await ChildReports.ReadAsync(blobs, catalog, seed, workflowId, child, claimed.Signal.Payload, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case WaitDecision.Claimed claimed:
                        wake = new AgentWake.Signal(claimed.Signal.WaitKey, claimed.Signal.Payload);
                        break;
                    case WaitDecision.TimedOut:
                        wake = new AgentWake.TimedOut();
                        break;
                    default:
                        context.SetOutput(new SlotOutput.Held(wait.WaitKey, wait.Deadline, wait.Then) { Nodes = nodesBefore, SegmentStart = segmentStart, RoutedBy = version }, AgentJson.Default.SlotOutput);
                        return;
                }
                var woken = await RunNodeAsync(
                    services, agent, blobs, seed, workflowId, context, wait.Then, null, revoked, clock, cancellationToken, wake, child: childEnd)
                    .ConfigureAwait(false);
                await CommitAndContinueAsync(
                    store, blobs, seed, rawSeed, tags, workflowId, context, wait.Then.Node, wait.Then.State, woken, nodesBefore + 1, segmentStart, clock, cancellationToken)
                    .ConfigureAwait(false);
                return;

                ValueTask<WaitDecision> DecideAsync()
                {
                    var decidedAt = clock.GetUtcNow();
                    return inbox.DecideAsync(
                        new WaitRequest
                        {
                            WorkflowId = workflowId,
                            SlotId = context.JobId,
                            WaitKey = wait.WaitKey,
                            Successor = AgentRuns.Successor(
                                context.JobId, rawSeed, catalog.Queue, tags, drainsAfter ? decidedAt : wait.Deadline ?? AgentRuns.NeverDue),
                            Deadline = wait.Deadline,
                        },
                        decidedAt, cancellationToken);
                }
            case SlotWork.Govern govern:
                await GovernAsync(
                    new GovernedSlot(services, agent, store, blobs, seed, rawSeed, tags, workflowId, slot, parentOutput, context, clock, drainsAfter, nodesBefore), govern, controls!,
                    subject!, cancellationToken).ConfigureAwait(false);
                return;
            case SlotWork.RunBranch branch:
                var branchStep = await RunNodeAsync(
                    services, agent, blobs, seed, workflowId, context, new Route(branch.Node, branch.State), null, revoked, clock, cancellationToken,
                    branch: branch.Branch)
                    .ConfigureAwait(false);
                await CommitAsync(
                    blobs, seed, workflowId, context, branch.Node, branch.State, AgentRuns.InBranch(branch.Node, branchStep), nodesBefore + 1, segmentStart, version,
                    cancellationToken)
                    .ConfigureAwait(false);
                return;
            case SlotWork.RunNode run:
                var joined = branches is null ? null : await ReadBranchesAsync(blobs, seed, workflowId, branches, cancellationToken).ConfigureAwait(false);
                var step = await RunNodeAsync(
                    services, agent, blobs, seed, workflowId, context, run.Route, joined, revoked, clock, cancellationToken, after: run.After)
                    .ConfigureAwait(false);
                await CommitAndContinueAsync(store, blobs, seed, rawSeed, tags, workflowId, context, run.Node, run.State, step, nodesBefore + 1, segmentStart, clock, cancellationToken)
                    .ConfigureAwait(false);
                return;
        }

        ControlHoldRequest HoldFor(HoldReason reason, Guid controlId) => new()
        {
            WorkflowId = workflowId,
            SlotId = context.JobId,
            Attempt = context.Attempt,
            Successor = AgentRuns.Successor(context.JobId, rawSeed, catalog.Queue, tags, AgentRuns.NeverDue, slot.Branch),
            Reason = reason,
            ControlId = controlId,
        };
    }

    private void MarkRunWhoseDelayOrDeadlineMayHavePassed(Guid runId) => catalog.Marks.MarkIfRoom(runId);

    /// <summary>
    /// Ends the slot when <paramref name="decided"/> stops it from doing its work. A hold for a control, now
    /// or on an earlier attempt, sets the output that hands the work to the held successor, then reads the
    /// control fresh: when it was lifted or released before the hold was written, the lift found no hold to
    /// release, so the slot moves its own successor to now. A budget hold reads the budget it names instead,
    /// through <paramref name="budgetFits"/>: when it takes the reservation now, a settle or a change freed it
    /// before the hold was written, so the slot moves its successor to now. A run that ended sets the cancel. True when
    /// the slot is done; false when it goes on, with the claim, the timeout, or the wait hold of a waiting slot.
    /// </summary>
    private async ValueTask<bool> HeldAsync(
        IJobStore store, AgentSeed seed, AgentSlot slot, SlotOutput? parentOutput, JobContext context, WaitDecision? decided, TimeProvider clock,
        int nodes, Func<Guid, CancellationToken, ValueTask<bool>>? budgetFits, CancellationToken cancellationToken)
    {
        switch (decided)
        {
            case WaitDecision.Held { Hold: { Reason: not HoldReason.Wait, ControlId: { } controlId } hold }:
                context.SetOutput(AgentRuns.Paused(hold.Reason, controlId, slot, parentOutput, nodes), AgentJson.Default.SlotOutput);
                bool resumes;
                var actor = AgentSlot.WireName;
                if (hold.Reason == HoldReason.BudgetExhausted)
                {
                    resumes = budgetFits is null || await budgetFits(controlId, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var control = await ((IAgentControlStore)store).GetControlAsync(controlId, cancellationToken).ConfigureAwait(false);
                    resumes = control is not { LiftedAt: null };
                    actor = control?.LiftedBy ?? actor;
                }
                if (resumes)
                {
                    var now = clock.GetUtcNow();
                    await store.RescheduleAsync(hold.SuccessorJobId, now, actor, now, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                return true;
            case WaitDecision.RunEnded:
                await EndCancelledAsync(store, seed, context, nodes, clock.GetUtcNow()).ConfigureAwait(false);
                return true;
            case WaitDecision.NotLive:
                throw new InvalidOperationException($"Agent run {seed.RunId}: slot {context.JobId} is no longer leased, so it decides nothing.");
            default:
                return false;
        }
    }

    /// <summary>
    /// Commits a node's step, then appends the one due-now successor when the run goes on: the slot that rolls the
    /// run over into a new segment when the segment ran its share of node executions, else the next slot.
    /// </summary>
    private async ValueTask CommitAndContinueAsync(
        IJobStore store, IStateBlobStore blobs, AgentSeed seed, byte[] rawSeed, JobTags tags, Guid workflowId, JobContext context,
        string node, StateAddress input, NodeStep step, int nodes, int segmentStart, TimeProvider clock, CancellationToken cancellationToken)
    {
        var agent = catalog.Find(seed.Definition);
        var output = await CommitAsync(blobs, seed, workflowId, context, node, input, step, nodes, segmentStart, agent.Definition.Version, cancellationToken)
            .ConfigureAwait(false);
        if (AgentRuns.AppendsSuccessor(output, isChild: seed.Chain.Count > 0))
        {
            var appendedAt = clock.GetUtcNow();
            var successor = AgentRuns.RollOverDue(output, agent.Limits.NodesPerSegment)
                ? AgentRuns.RollOverSlot(context.JobId, rawSeed, catalog.Queue, tags, appendedAt)
                : AgentRuns.Successor(context.JobId, rawSeed, catalog.Queue, tags, appendedAt);
            await AppendAsync(store, seed, workflowId, context, [successor], appendedAt, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Continues the run in its next segment, with the root slot that does the work <paramref name="resume"/>, the
    /// committed output of this slot's parent, says comes next. The new segment holds the states that work reads,
    /// the output it continues from, and the run's index rows; the store moves the run's unconsumed signals and
    /// its budgets there. <paramref name="from"/> is the parent slot. A retry after the continue committed finds the segment there and sets the same output. When
    /// the run was cancelled first, the slot's output becomes the cancel instead.
    /// </summary>
    private async ValueTask RollOverAsync(
        IJobStore store, AgentSeed seed, byte[] rawSeed, JobTags tags, Guid workflowId, JobContext context, Guid from, SlotOutput resume, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var continuations = store as IRunContinuationStore ?? throw AgentCatalog.MissingCapability(store);
        var segment = RunSegments.Next(workflowId);
        var rolled = new SlotOutput.RolledOver(segment, from, resume) { Nodes = resume.Nodes };
        var bytes = JsonSerializer.SerializeToUtf8Bytes<SlotOutput>(rolled, AgentJson.Default.SlotOutput);
        var address = StateAddress.Of(seed.RunKey, bytes);
        var now = clock.GetUtcNow();
        var continued = await continuations.ContinueRunAsync(
            new RunContinuation
            {
                RunId = seed.RunId,
                From = workflowId,
                Segment = new WorkflowDefinition
                {
                    WorkflowId = segment,
                    Name = seed.Definition,
                    Members = [AgentRuns.SegmentRoot(context.JobId, address, rawSeed, catalog.Queue, tags, now)],
                },
                Attributes = AgentRuns.IndexRows(seed),
                States = [.. AgentRuns.StatesOf(resume).Select(state => state.Bytes)],
                OutputAddress = address.Bytes,
                Output = bytes,
            },
            now, cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (continued)
        {
            case WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateWorkflow:
                context.SetOutput<SlotOutput>(rolled, AgentJson.Default.SlotOutput);
                return;
            case WorkflowEnqueueResult.WorkflowCancelled:
                await EndCancelledAsync(store, seed, context, rolled.Nodes, now).ConfigureAwait(false);
                return;
            default:
                throw new InvalidOperationException($"Agent run {seed.RunId}: continuing segment {workflowId} in {segment} returned {continued}.");
        }
    }

    private static async ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, RegisteredAgent agent, IStateBlobStore blobs, AgentSeed seed, Guid workflowId, JobContext context,
        Route route, IReadOnlyDictionary<string, (BranchResult, ReadOnlyMemory<byte>)>? joined, IReadOnlyList<string> revoked,
        TimeProvider clock, CancellationToken cancellationToken, AgentWake? wake = null, SlotOutput.Governed? after = null, ChildEnd? child = null,
        string? branch = null)
    {
        var (node, input, cursor) = route;
        var state = await ReadStateAsync(blobs, seed, workflowId, input, cancellationToken).ConfigureAwait(false);
        var agentContext = new AgentContext(seed.RunId, context.JobId, context.Attempt, node, cancellationToken)
        {
            Revoked = revoked,
            ChildEnded = child,
            Cursor = cursor,
            Branch = branch,
            RunsRoutesTwice = context.UnderTestHarness,
        };
        if (after is not null)
        {
            var result = after.Result is { } address
                ? await ReadStateAsync(blobs, seed, workflowId, address, cancellationToken).ConfigureAwait(false)
                : ReadOnlyMemory<byte>.Empty;
            agentContext.Effected = new EffectResult(after.Verdict, after.Reason, result);
        }
        return AgentRuns.Admit(seed, node, await agent.RunNodeAsync(services, node, state, agentContext, clock, joined, wake).ConfigureAwait(false));
    }

    /// <summary>
    /// Puts every state of <paramref name="step"/>, then sets the slot's output to their addresses, with the run at
    /// <paramref name="nodes"/> node executions, <paramref name="segmentStart"/> of them before this segment, and its routes
    /// committed by <paramref name="version"/> of the agent.
    /// </summary>
    private static async ValueTask<SlotOutput> CommitAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, JobContext context, string node, StateAddress input, NodeStep step, int nodes,
        int segmentStart, int version, CancellationToken cancellationToken)
    {
        foreach (var state in step.States)
        {
            await PutStateAsync(blobs, seed, workflowId, state, cancellationToken).ConfigureAwait(false);
        }
        var output = AgentRuns.Output(node, input, step, seed.RunKey) with { Nodes = nodes, SegmentStart = segmentStart, RoutedBy = version };
        context.SetOutput(output, AgentJson.Default.SlotOutput);
        return output;
    }

    private static async ValueTask<IReadOnlyDictionary<string, (BranchResult, ReadOnlyMemory<byte>)>> ReadBranchesAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, IReadOnlyList<BranchTip> branches, CancellationToken cancellationToken)
    {
        var joined = new Dictionary<string, (BranchResult, ReadOnlyMemory<byte>)>(StringComparer.Ordinal);
        foreach (var branch in branches)
        {
            var result = AgentRuns.BranchResultOf(branch.Slot, branch.Output);
            var state = result is BranchResult.Completed completed
                ? await ReadStateAsync(blobs, seed, workflowId, completed.State, cancellationToken).ConfigureAwait(false)
                : ReadOnlyMemory<byte>.Empty;
            joined.Add(branch.Name, (result, state));
        }
        return joined;
    }

    /// <summary>
    /// The latest slot of each branch of fork <paramref name="fork"/>, by name: the branch slot, or, after a control held
    /// the branch, the slot that does its work once the control ends.
    /// </summary>
    private static async ValueTask<IReadOnlyList<BranchTip>> ReadBranchTipsAsync(
        IJobStore store, AgentSeed seed, Guid fork, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var tips = new List<BranchTip>(names.Count);
        foreach (var name in names)
        {
            var (id, heldBy) = (LineageIds.Branch(fork, name), (SlotOutput.Paused?)null);
            while (true)
            {
                var branch = await store.GetJobAsync(id, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Agent run {seed.RunId}: the slot {id} of fan-out branch '{name}' does not exist.");
                var output = await ReadOutputAsync(store, branch, cancellationToken).ConfigureAwait(false);
                if (output is not SlotOutput.Paused paused)
                {
                    tips.Add(new BranchTip(name, branch, output, heldBy));
                    break;
                }
                (id, heldBy) = (AgentRuns.NextOf(id, paused), paused);
            }
        }
        return tips;
    }

    internal static async ValueTask<SlotOutput?> ReadOutputAsync(IJobStore store, JobRecord slot, CancellationToken cancellationToken)
        => slot.State == JobState.Succeeded
            ? OutputOf(await store.GetJobOutputAsync(slot.JobId, cancellationToken).ConfigureAwait(false))
            : null;

    internal static async ValueTask<IReadOnlyDictionary<Guid, SlotOutput>> ReadOutputsAsync(
        IJobStore store, IEnumerable<JobRecord> slots, CancellationToken cancellationToken)
    {
        Guid[] committed = [.. slots.Where(slot => slot.State == JobState.Succeeded).Select(slot => slot.JobId)];
        var outputs = new Dictionary<Guid, SlotOutput>(committed.Length);
        if (store is not IJobOutputBatchStore batch)
        {
            foreach (var id in committed)
            {
                Add(id, await store.GetJobOutputAsync(id, cancellationToken).ConfigureAwait(false));
            }
            return outputs;
        }
        foreach (var page in committed.Chunk(store.Bounds.MaxMonitorPageSize))
        {
            foreach (var (id, bytes) in await batch.GetJobOutputsAsync(page, cancellationToken).ConfigureAwait(false))
            {
                Add(id, bytes);
            }
        }
        return outputs;

        void Add(Guid id, ReadOnlyMemory<byte>? bytes)
        {
            if (OutputOf(bytes) is { } output)
            {
                outputs[id] = output;
            }
        }
    }

    internal static SlotOutput? OutputOf(ReadOnlyMemory<byte>? bytes)
        => bytes is { Length: > 0 } read ? JsonSerializer.Deserialize(read.Span, AgentJson.Default.SlotOutput) : null;

    /// <summary>
    /// Appends <paramref name="members"/> to the run. When the run was cancelled first, the slot's output
    /// becomes the cancel instead, so the run reads Cancelled whether or not this attempt is.
    /// </summary>
    private async ValueTask AppendAsync(
        IJobStore store, AgentSeed seed, Guid workflowId, JobContext context, IReadOnlyList<NewJob> members, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var appended = await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = members, IsAppend = true }, now,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (appended)
        {
            case WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateMember:
                return;
            case WorkflowEnqueueResult.WorkflowCancelled:
                var buffered = OutputOf(context.BufferedOutput)!;
                await EndCancelledAsync(store, seed, context, buffered.Nodes, now, nodeRan: AgentRuns.NodeOf(buffered)).ConfigureAwait(false);
                return;
            default:
                throw new InvalidOperationException($"Agent run {seed.RunId}: appending {members.Count} slot(s) returned {appended}.");
        }
    }

    /// <summary>
    /// Sets the slot's output to the cancel of a run that ended while it ran, with <paramref name="nodeRan"/>, the node it ran
    /// before it found the cancel, and probes a child run's end.
    /// </summary>
    private async ValueTask EndCancelledAsync(IJobStore store, AgentSeed seed, JobContext context, int nodes, DateTimeOffset now, string? nodeRan = null)
    {
        context.SetOutput<SlotOutput>(
            new SlotOutput.Ended(RunEnd.Cancelled, ["The run was cancelled."], nodes) { Node = nodeRan }, AgentJson.Default.SlotOutput);
        await ProbeChildEndAsync(store, seed, context, now).ConfigureAwait(false);
    }

    /// <summary>
    /// Records how <paramref name="rerunOf"/>, the execution that rerun slot <paramref name="rerun"/> runs again,
    /// ended, and whether the node ran again. Nothing for a slot that is not a rerun, does not resume a held one, and
    /// does not run the node of a rerun that released its delay again.
    /// </summary>
    private static async ValueTask ResolveRerunAsync(
        IJobStore store, AgentSeed seed, Guid workflowId, RerunLink? rerun, JobRecord? rerunOf, bool ran, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (rerun is not null && rerunOf is not null)
        {
            await ((IGovernanceAuditStore)store).AppendGovernanceRecordsAsync(
                [AgentGovernance.RerunResolved(seed, workflowId, rerun.Slot, rerunOf.JobId, RerunRules.Resolution(rerunOf), ran)],
                clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The facts that the <paramref name="active"/> controls match on at the node start of slot <paramref name="slotId"/>
    /// of <paramref name="seed"/>'s run, with <paramref name="lineage"/>, or of the run before it has a slot.
    /// </summary>
    internal static async ValueTask<ControlSubject> SubjectAsync(
        IJobStore store, AgentSeed seed, Guid? slotId, SlotLineage? lineage, IReadOnlyList<ControlRow> active, CancellationToken cancellationToken)
        => AgentRuns.Subject(seed, slotId, lineage) with
        {
            Joins = lineage is null ? new HashSet<Guid>() : await CancelledJoinsAsync(store, seed, lineage, active, cancellationToken).ConfigureAwait(false),
            Branches = lineage is null ? new HashSet<Guid>() : await DrainedBranchesAsync(store, seed, lineage, active, cancellationToken).ConfigureAwait(false),
        };

    /// <summary>
    /// The executions that the <paramref name="active"/> execution cancels name and that cancel the slot with
    /// <paramref name="lineage"/> as a branch of their join; empty for a slot that runs no branch. A cancel of the join
    /// itself matches without a read, since a run lists its join before the fork commits it. A cancel of another slot of
    /// <paramref name="seed"/>'s run matches when that slot's lineage holds the join.
    /// </summary>
    private static async ValueTask<IReadOnlySet<Guid>> CancelledJoinsAsync(
        IJobStore store, AgentSeed seed, SlotLineage lineage, IReadOnlyList<ControlRow> active, CancellationToken cancellationToken)
    {
        var joins = new HashSet<Guid>();
        if (AgentRuns.JoinOf(lineage) is not { } join)
        {
            return joins;
        }
        foreach (var row in active)
        {
            if (row is not { Verb: ControlVerb.Cancel, ScopeKind: ControlScopeKind.Level, ScopeKey: ControlLevels.Execution }
                || !Guid.TryParse(row.ScopeValue, out var execution))
            {
                continue;
            }
            if (execution == join
                || (await NamedLineageAsync(store, seed, row, execution, cancellationToken).ConfigureAwait(false) is { } named
                    && AgentControlRules.CancelsBranch(named, lineage)))
            {
                joins.Add(execution);
            }
        }
        return joins;
    }

    /// <summary>
    /// The executions that the <paramref name="active"/> execution drains name and that drain the slot with
    /// <paramref name="lineage"/> at the join whose work it does; empty for a slot that does no join's work.
    /// </summary>
    private static async ValueTask<IReadOnlySet<Guid>> DrainedBranchesAsync(
        IJobStore store, AgentSeed seed, SlotLineage lineage, IReadOnlyList<ControlRow> active, CancellationToken cancellationToken)
    {
        var branches = new HashSet<Guid>();
        if (AgentRuns.JoinWorkOf(lineage) is null)
        {
            return branches;
        }
        foreach (var row in active)
        {
            if (row is not { Verb: ControlVerb.Drain, ScopeKind: ControlScopeKind.Level, ScopeKey: ControlLevels.Execution }
                || !Guid.TryParse(row.ScopeValue, out var execution))
            {
                continue;
            }
            if (await NamedLineageAsync(store, seed, row, execution, cancellationToken).ConfigureAwait(false) is { } named
                && AgentControlRules.DrainsAtJoin(named, lineage))
            {
                branches.Add(execution);
            }
        }
        return branches;
    }

    /// <summary>
    /// The lineage of slot <paramref name="execution"/>, which <paramref name="row"/> names, when it is a slot of
    /// <paramref name="seed"/>'s run; null otherwise.
    /// </summary>
    private static async ValueTask<SlotLineage?> NamedLineageAsync(
        IJobStore store, AgentSeed seed, ControlRow row, Guid execution, CancellationToken cancellationToken)
        => row.RunId == seed.RunId && await store.GetJobAsync(execution, cancellationToken).ConfigureAwait(false) is { WireName: AgentSlot.WireName } named
            ? await LineageAsync(store, execution, JsonSerializer.Deserialize(named.Payload.Span, AgentJson.Default.AgentSlot)!, named.State, cancellationToken)
                .ConfigureAwait(false)
            : null;

    /// <summary>The lineage of slot <paramref name="id"/>, whose payload is <paramref name="slot"/> and whose job is in <paramref name="state"/>, from the store.</summary>
    internal static async ValueTask<SlotLineage> LineageAsync(
        IJobStore store, Guid id, AgentSlot slot, JobState state, CancellationToken cancellationToken)
    {
        var read = new Dictionary<Guid, RunSlot>();
        var purged = new HashSet<Guid>();
        while (true)
        {
            switch (SlotLineage.Walk(id, slot, state, read, purged.Contains))
            {
                case LineageWalk.Known known:
                    return known.Lineage;
                case LineageWalk.Needs { SlotId: var needed }:
                    if (await store.GetJobAsync(needed, cancellationToken).ConfigureAwait(false) is not { } job)
                    {
                        purged.Add(needed);
                        break;
                    }
                    read.Add(needed, new RunSlot(
                        job, JsonSerializer.Deserialize(job.Payload.Span, AgentJson.Default.AgentSlot)!,
                        await ReadOutputAsync(store, job, cancellationToken).ConfigureAwait(false)));
                    break;
            }
        }
    }

    /// <summary>The committed output stored as a state at <paramref name="address"/>: the one a segment's root continues from.</summary>
    internal static async ValueTask<SlotOutput> ReadOutputAtAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, StateAddress address, CancellationToken cancellationToken)
        => JsonSerializer.Deserialize((await ReadStateAsync(blobs, seed, workflowId, address, cancellationToken).ConfigureAwait(false)).Span, AgentJson.Default.SlotOutput)!;

    internal static async ValueTask<ReadOnlyMemory<byte>> ReadStateAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, StateAddress address, CancellationToken cancellationToken)
    {
        var bytes = await blobs.GetStateBlobAsync(workflowId, address.Bytes, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Agent run {seed.RunId}: no state is stored at address {address}.");
        return address.Matches(seed.RunKey, bytes.Span)
            ? bytes
            : throw new AgentStateIntegrityException(seed.RunId, address.ToString());
    }

    internal static async ValueTask<StateAddress> PutStateAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, byte[] state, CancellationToken cancellationToken)
    {
        var address = StateAddress.Of(seed.RunKey, state);
        var put = await blobs.PutStateBlobAsync(workflowId, address.Bytes, state, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return put is StateBlobPutResult.WorkflowNotFound
            ? throw new InvalidOperationException($"Agent run {seed.RunId}: its workflow {workflowId} no longer exists.")
            : address;
    }
}
