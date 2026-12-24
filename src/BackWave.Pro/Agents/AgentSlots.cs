using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>Which page of which segment <see cref="AgentMonitor.ListSlotsAsync"/> reads.</summary>
public sealed record AgentSlotQuery
{
    /// <summary>The segment to read, one of <see cref="AgentRun.Segments"/>, or null for the segment the run goes on in now.</summary>
    public Guid? Segment { get; init; }

    /// <summary>
    /// The <see cref="AgentSlotView.ExecutionId"/> of the last slot of the previous page, as <see cref="AgentSlotPage.Next"/>
    /// returns it, or null for the first page.
    /// </summary>
    public Guid? After { get; init; }

    /// <summary>The largest page, at least 1, clamped to the store's largest monitor page. Defaults to 100.</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>One page of the slots of one segment of a run, as <see cref="AgentMonitor.ListSlotsAsync"/> reads it.</summary>
public sealed record AgentSlotPage
{
    /// <summary>The segment the slots are in.</summary>
    public required Guid Segment { get; init; }

    /// <summary>The slots, in the order the run appended them.</summary>
    public required IReadOnlyList<AgentSlotView> Slots { get; init; }

    /// <summary>The <see cref="AgentSlotQuery.After"/> of the next page, or null when this page is the last.</summary>
    public Guid? Next { get; init; }
}

/// <summary>
/// One slot of a run: the job that did one step of the run's work, what it was appended to do, where its job is, and
/// what it committed. A slot that runs a node is a node execution. The run also appends a governed slot after a node
/// that proposes an effect, which decides and dispatches the effect, and pass-through slots, which fork a fan-out,
/// hold, release a delay, report a child run's end, or roll the run over into a new segment.
/// </summary>
public sealed record AgentSlotView
{
    /// <summary>
    /// The slot's id, the same across its attempts. For a node slot it is the <see cref="AgentNodeExecution.ExecutionId"/>
    /// that the run's <see cref="AgentRun.History"/> and <see cref="AgentRun.Pending"/> show. Apply an execution control to
    /// it with <see cref="AgentControlScope.Execution"/>.
    /// </summary>
    public required Guid ExecutionId { get; init; }

    /// <summary>The segment the slot is in.</summary>
    public required Guid Segment { get; init; }

    /// <summary>What the slot was appended to do.</summary>
    public required AgentSlotKind Kind { get; init; }

    /// <summary>
    /// For a node slot, the node it runs, by the name that the decision before it routed to; null for a governed or a
    /// pass-through slot. A slot routed to the start node names, once it commits a decision of its node, the node that
    /// its committed output records, so a run that an earlier version started shows where it started.
    /// </summary>
    public string? Node { get; init; }

    /// <summary>The fan-out branch the slot runs in, or null on the run's main chain.</summary>
    public string? Branch { get; init; }

    /// <summary>For a governed slot, the effect it decides; null otherwise.</summary>
    public string? Effect { get; init; }

    /// <summary>For a rerun, the execution it runs again; null otherwise.</summary>
    public Guid? RerunOf { get; init; }

    /// <summary>Where the slot's job is.</summary>
    public required AgentSlotStatus Status { get; init; }

    /// <summary>The attempts its job has started, 0 before the first.</summary>
    public required int Attempts { get; init; }

    /// <summary>
    /// When its job is due: when its next attempt may start, or, for a slot that waits for a signal, an approval, a
    /// delay, or a hold, when that wait times out.
    /// </summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>
    /// When the run appended the slot, from its job's history; null when the store records no job history, cannot
    /// read a page of histories in one call, or no longer keeps the slot's oldest transitions.
    /// </summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>
    /// When its first attempt started, from its job's history; null before the first attempt, and when
    /// <see cref="QueuedAt"/> is null.
    /// </summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When its job ended, or null while it has not.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// What the slot committed, or null until it commits, and for a slot that commits nothing, such as a slot that
    /// reports a child run's end.
    /// </summary>
    public AgentSlotDecision? Decision { get; init; }
}

/// <summary>What a slot was appended to do.</summary>
public enum AgentSlotKind
{
    /// <summary>Run a node: the start node, the node a decision routed to, a fan-out branch, a join, or a node that waits.</summary>
    Node,

    /// <summary>Decide and dispatch the effect the node before it proposed, and wait for its approval when a policy asks for one.</summary>
    Governed,

    /// <summary>Carry the run on without running a node: fork a fan-out, hold, release a delay, report a child run's end, or roll over.</summary>
    PassThrough,
}

/// <summary>Where a slot's job is.</summary>
public enum AgentSlotStatus
{
    /// <summary>It waits for its first attempt: it is due later, or its parent has not ended.</summary>
    Queued,

    /// <summary>An attempt runs it now.</summary>
    Running,

    /// <summary>An attempt failed, and it waits for its next one.</summary>
    Retrying,

    /// <summary>An attempt succeeded and committed what <see cref="AgentSlotView.Decision"/> shows.</summary>
    Committed,

    /// <summary>Its attempts ran out, or the store quarantined it, before it committed.</summary>
    Failed,

    /// <summary>It was cancelled before it committed.</summary>
    Cancelled,
}

/// <summary>How a governed effect ended.</summary>
public enum AgentEffectOutcome
{
    /// <summary>The effect was dispatched and returned a result.</summary>
    Succeeded,

    /// <summary>A policy, a control, a budget, or an approver denied it, so it was never dispatched.</summary>
    Denied,

    /// <summary>It was dispatched, and no result was read back, so whether it took effect is not known.</summary>
    Unknown,
}

/// <summary>A fan-out branch: its name and the node it runs.</summary>
/// <param name="Name">The branch's name.</param>
/// <param name="Node">The node it runs.</param>
public sealed record AgentBranchRoute(string Name, string Node);

/// <summary>The states a slot received and committed, as JSON, as <see cref="AgentMonitor.GetSlotStatesAsync"/> reads them.</summary>
/// <param name="Input">
/// The state the slot's node received; null for a governed or a pass-through slot, and for a slot that nothing decides yet.
/// </param>
/// <param name="Output">
/// The state its committed decision carries the run on with: the state a continue, a complete, a delay, a suspend, a
/// proposal, a child start, a fan-out's join, or a governed slot hands on. Null before it commits and for any other decision.
/// </param>
public sealed record AgentSlotStates(JsonElement? Input, JsonElement? Output);

/// <summary>
/// What a slot committed. A node slot commits its node's decision; a governed slot commits the effect's outcome or
/// asks for an approval; a pass-through slot commits how it carried the run on. A slot of any kind commits
/// <see cref="Refuse"/> instead when its agent lacks the node its work names. A decision holds no state and no effect
/// parameters: read the states with <see cref="AgentMonitor.GetSlotStatesAsync"/>, and the parameters of a pending
/// approval in <see cref="AgentWait.Approval"/>. As JSON, the <c>kind</c> property names the decision.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Continue), nameof(Continue))]
[JsonDerivedType(typeof(Complete), nameof(Complete))]
[JsonDerivedType(typeof(Fail), nameof(Fail))]
[JsonDerivedType(typeof(Refuse), nameof(Refuse))]
[JsonDerivedType(typeof(FanOut), nameof(FanOut))]
[JsonDerivedType(typeof(Delay), nameof(Delay))]
[JsonDerivedType(typeof(Suspend), nameof(Suspend))]
[JsonDerivedType(typeof(Propose), nameof(Propose))]
[JsonDerivedType(typeof(StartChild), nameof(StartChild))]
[JsonDerivedType(typeof(Govern), nameof(Govern))]
[JsonDerivedType(typeof(AwaitApproval), nameof(AwaitApproval))]
[JsonDerivedType(typeof(Fork), nameof(Fork))]
[JsonDerivedType(typeof(Release), nameof(Release))]
[JsonDerivedType(typeof(WaitOn), nameof(WaitOn))]
[JsonDerivedType(typeof(Hold), nameof(Hold))]
[JsonDerivedType(typeof(End), nameof(End))]
[JsonDerivedType(typeof(RollOver), nameof(RollOver))]
public abstract record AgentSlotDecision
{
    private AgentSlotDecision()
    {
    }

    /// <summary>The node continued the run at node <paramref name="Next"/>.</summary>
    /// <param name="Next">The node that runs next.</param>
    public sealed record Continue(string Next) : AgentSlotDecision;

    /// <summary>The node completed the run, or its fan-out branch.</summary>
    public sealed record Complete : AgentSlotDecision;

    /// <summary>The node failed the run, or its fan-out branch, for <paramref name="Reason"/>.</summary>
    /// <param name="Reason">Why the node failed.</param>
    public sealed record Fail(string Reason) : AgentSlotDecision;

    /// <summary>
    /// The slot did not do its work, because its work names node <paramref name="Node"/>, the agent on the host that
    /// took the slot has no node by that name, and no move maps the name to one. The slot failed the run, or its fan-out
    /// branch, for <paramref name="Reason"/>. A run reaches such a node when a deploy renamed or removed a node that an
    /// earlier version routed the run to, or when a deploy added a node and did not raise the agent's version.
    /// </summary>
    /// <param name="Node">The node name that the agent lacks: the node the slot was to run, or the node after its work.</param>
    /// <param name="Reason">Which node the agent lacks, the nodes it has, and how to fix the deploy.</param>
    public sealed record Refuse(string Node, string Reason) : AgentSlotDecision;

    /// <summary>The node fanned out to <paramref name="Branches"/>, which node <paramref name="Join"/> joins.</summary>
    /// <param name="Branches">The branches, each with the node it runs.</param>
    /// <param name="Join">The node that runs once every branch ended.</param>
    public sealed record FanOut(IReadOnlyList<AgentBranchRoute> Branches, string Join) : AgentSlotDecision;

    /// <summary>The node delayed the run until <paramref name="Until"/>, when node <paramref name="Next"/> runs.</summary>
    /// <param name="Until">When the delay ends.</param>
    /// <param name="Next">The node that runs then.</param>
    public sealed record Delay(DateTimeOffset Until, string Next) : AgentSlotDecision
    {
        /// <summary>
        /// How long the node asked to wait, exactly as it gave it, when it gave the delay as a duration. Null when it gave
        /// an instant, and for a delay that an earlier BackWave version committed. <see cref="Until"/> counts this duration
        /// from the moment the node returned, which is a little before the slot ended.
        /// </summary>
        public TimeSpan? For { get; init; }
    }

    /// <summary>The node suspended the run until signal <paramref name="Signal"/> comes or <paramref name="Deadline"/> passes, and then runs again.</summary>
    /// <param name="Signal">The name of the signal it waits for.</param>
    /// <param name="Deadline">When the wait times out, or null when it waits until the signal comes.</param>
    public sealed record Suspend(string Signal, DateTimeOffset? Deadline) : AgentSlotDecision;

    /// <summary>The node proposed governed effect <paramref name="Effect"/>; the governed slot after it decides it, then node <paramref name="Next"/> runs.</summary>
    /// <param name="Effect">The effect's name.</param>
    /// <param name="Next">The node that runs after the effect.</param>
    public sealed record Propose(string Effect, string Next) : AgentSlotDecision;

    /// <summary>The node started a child run of agent <paramref name="Agent"/>; node <paramref name="Next"/> runs once the child ends.</summary>
    /// <param name="Agent">The child's agent.</param>
    /// <param name="Next">The node that runs after the child ends.</param>
    public sealed record StartChild(string Agent, string Next) : AgentSlotDecision;

    /// <summary>
    /// The governed slot decided effect <paramref name="Effect"/> of action <paramref name="ActionId"/>: it ended
    /// <paramref name="Outcome"/>, for <paramref name="Reason"/> when it did not succeed, and node <paramref name="Next"/> reads the outcome.
    /// </summary>
    /// <param name="Effect">The effect's name.</param>
    /// <param name="ActionId">The action: the node execution that proposed the effect.</param>
    /// <param name="Outcome">How the effect ended.</param>
    /// <param name="Reason">Why it was denied or its outcome is unknown, or null when it succeeded.</param>
    /// <param name="Next">The node that runs after the effect.</param>
    public sealed record Govern(string Effect, Guid ActionId, AgentEffectOutcome Outcome, string? Reason, string Next) : AgentSlotDecision;

    /// <summary>
    /// The governed slot asked for an approval of effect <paramref name="Effect"/> of action <paramref name="ActionId"/>,
    /// and the governed slot after it waits for the answer until <paramref name="Deadline"/>.
    /// </summary>
    /// <param name="Effect">The effect's name.</param>
    /// <param name="ActionId">The action: the node execution that proposed the effect.</param>
    /// <param name="ActionHash">The hash an approver answers, as <see cref="AgentPendingApproval.ActionHash"/> shows it.</param>
    /// <param name="Required">The capabilities the effect requires.</param>
    /// <param name="Deadline">When the wait for the answer times out.</param>
    public sealed record AwaitApproval(string Effect, Guid ActionId, string ActionHash, IReadOnlyList<string> Required, DateTimeOffset Deadline)
        : AgentSlotDecision;

    /// <summary>The pass-through slot appended the slots of <paramref name="Branches"/> and of their join, node <paramref name="Join"/>.</summary>
    /// <param name="Branches">The branches, each with the node it runs.</param>
    /// <param name="Join">The node that runs once every branch ended.</param>
    public sealed record Fork(IReadOnlyList<AgentBranchRoute> Branches, string Join) : AgentSlotDecision;

    /// <summary>The pass-through slot appended the slot that runs node <paramref name="Next"/> once the delay ends, at <paramref name="Until"/>.</summary>
    /// <param name="Until">When the delay ends.</param>
    /// <param name="Next">The node that runs then.</param>
    public sealed record Release(DateTimeOffset Until, string Next) : AgentSlotDecision;

    /// <summary>
    /// The slot found no signal, or no end of the child run, yet, and appended the slot that waits on for it until
    /// <paramref name="Deadline"/>.
    /// </summary>
    /// <param name="Signal">The name of the signal it waits for, or null when it waits for a child run.</param>
    /// <param name="ChildRunId">The child run whose end it waits for, or null when it waits for a signal.</param>
    /// <param name="Deadline">When the wait times out, or null when it waits until the signal or the end comes.</param>
    public sealed record WaitOn(string? Signal, Guid? ChildRunId, DateTimeOffset? Deadline) : AgentSlotDecision;

    /// <summary>
    /// A control or a budget held the run here, before the slot did its work, and the slot appended the slot that does
    /// that work once the hold ends.
    /// </summary>
    /// <param name="Reason">
    /// <see cref="AgentWaitReason.Paused"/> for a disable, <see cref="AgentWaitReason.Quarantined"/> for a quarantine,
    /// or <see cref="AgentWaitReason.BudgetExhausted"/> for a budget with too little left.
    /// </param>
    /// <param name="ControlId">The disable or the quarantine that held the run, or null for a budget.</param>
    public sealed record Hold(AgentWaitReason Reason, Guid? ControlId) : AgentSlotDecision;

    /// <summary>
    /// A control or a limit ended the run here, before the slot did its work, unless <see cref="NodeRan"/> is true. Then
    /// the slot ran its node and found the run cancelled when it appended its next slot, and the run's history lists that node execution.
    /// </summary>
    /// <param name="Status">
    /// How the run ended: <see cref="AgentRunStatus.Cancelled"/>, <see cref="AgentRunStatus.Drained"/>, or
    /// <see cref="AgentRunStatus.Failed"/> when it passed one of its limits.
    /// </param>
    /// <param name="Reasons">The controls, or the limit, that ended it.</param>
    public sealed record End(AgentRunStatus Status, IReadOnlyList<string> Reasons) : AgentSlotDecision
    {
        /// <summary>True when the slot ran its node before a cancel ended the run; false when the run ended before the node ran.</summary>
        public bool NodeRan { get; init; }
    }

    /// <summary>The run rolled over here into segment <paramref name="Segment"/>, whose first slot does the work that comes next.</summary>
    /// <param name="Segment">The segment the run goes on in.</param>
    public sealed record RollOver(Guid Segment) : AgentSlotDecision;
}

internal static class AgentSlots
{
    public static IReadOnlyList<AgentSlotView> List(Guid segment, IReadOnlyList<RunSlot> slots, AgentSeed seed, string startNode)
    {
        var byId = slots.ToDictionary(slot => slot.Job.JobId);
        var views = new List<AgentSlotView>(slots.Count);
        foreach (var slot in slots)
        {
            var parent = slot.Payload.Parent is { } id ? byId.GetValueOrDefault(id) : null;
            var rerunOf = slot.Payload.Reruns is [.., var of] ? byId.GetValueOrDefault(of)?.Job.State : null;
            if (WorkOf(slot, parent, rerunOf, seed, startNode) is not { } work)
            {
                break;
            }
            views.Add(View(segment, slot, work, slot.Continued ?? parent?.Output, startNode));
        }
        return views;
    }

    public static AgentSlotView Timed(AgentSlotView slot, IReadOnlyList<JobTransition>? history) => history is [{ Ordinal: 0 } first, ..]
        ? slot with { QueuedAt = first.Timestamp, StartedAt = history.FirstOrDefault(t => t.State == JobState.Leased)?.Timestamp }
        : slot;

    public static SlotWork? WorkOf(RunSlot slot, RunSlot? parent, JobState? rerunOf, AgentSeed seed, string startNode)
    {
        if ((slot.Continued is null && parent is { Job.State: var parentState } && !parentState.IsTerminal())
            || (slot.Payload.Reruns is not null && rerunOf is { } gate && !gate.IsTerminal()))
        {
            return null;
        }
        return AgentRuns.Resolve(slot.Job.JobId, slot.Payload, seed, startNode, slot.Continued ?? parent?.Output, rerunOf);
    }

    public static StateAddress? InputOf(SlotWork work, SlotOutput? output) => KindOf(work, output).Kind == AgentSlotKind.Node
        ? work switch
        {
            SlotWork.RunNode run => run.State,
            SlotWork.RunBranch branch => branch.State,
            SlotWork.Wait wait => wait.Then.State,
            SlotWork.StartChild start => start.Then.State,
            _ => throw new UnreachableException($"A {work.GetType().Name} slot runs no node."),
        }
        : null;

    public static StateAddress? OutputOf(SlotOutput? output) => output switch
    {
        SlotOutput.Continued continued => continued.State,
        SlotOutput.Completed completed => completed.State,
        SlotOutput.FannedOut fannedOut => fannedOut.Then.State,
        SlotOutput.Delayed delayed => delayed.Then.State,
        SlotOutput.Suspended suspended => suspended.Then.State,
        SlotOutput.Proposed proposed => proposed.Then.State,
        SlotOutput.Spawning spawning => spawning.Then.State,
        SlotOutput.Governed governed => governed.Then.State,
        _ => null,
    };

    private static AgentSlotView View(Guid segment, RunSlot slot, SlotWork work, SlotOutput? parentOutput, string startNode)
    {
        var (kind, node) = KindOf(work, slot.Output);
        return new AgentSlotView
        {
            ExecutionId = slot.Job.JobId,
            Segment = segment,
            Kind = kind,
            Node = work is SlotWork.RunNode run && run.Node == startNode ? AgentRuns.NodeOf(slot.Output) ?? node : node,
            Branch = slot.Payload.Branch,
            Effect = work is SlotWork.Govern govern ? govern.Effect : null,
            RerunOf = slot.Payload.Reruns is [.., var of] ? of : SlotOutput.RerunAfter(parentOutput)?.Of,
            Status = StatusOf(slot.Job),
            Attempts = slot.Job.Attempt,
            DueAt = slot.Job.DueTime,
            EndedAt = slot.Job.TerminalAt,
            Decision = DecisionOf(slot.Output),
        };
    }

    private static (AgentSlotKind Kind, string? Node) KindOf(SlotWork work, SlotOutput? output) => work switch
    {
        SlotWork.RunNode { Due: not null } when output is SlotOutput.Released => (AgentSlotKind.PassThrough, null),
        SlotWork.RunNode run => (AgentSlotKind.Node, run.Node),
        SlotWork.RunBranch branch => (AgentSlotKind.Node, branch.Node),
        SlotWork.Wait wait => (AgentSlotKind.Node, wait.Then.Node),
        SlotWork.StartChild start => (AgentSlotKind.Node, start.Then.Node),
        SlotWork.Govern => (AgentSlotKind.Governed, null),
        SlotWork.Fork or SlotWork.Release or SlotWork.RollOver or SlotWork.Report or SlotWork.NoOp => (AgentSlotKind.PassThrough, null),
        _ => throw new UnreachableException($"Unknown slot work {work.GetType().Name}."),
    };

    private static AgentSlotStatus StatusOf(JobRecord job) => job.State switch
    {
        JobState.AwaitingParent => AgentSlotStatus.Queued,
        JobState.Scheduled => job.Attempt == 0 ? AgentSlotStatus.Queued : AgentSlotStatus.Retrying,
        JobState.Leased => AgentSlotStatus.Running,
        JobState.Succeeded => AgentSlotStatus.Committed,
        JobState.Cancelled => AgentSlotStatus.Cancelled,
        JobState.DeadLettered or JobState.Quarantined => AgentSlotStatus.Failed,
        _ => throw new UnreachableException($"Unknown job state {job.State}."),
    };

    private static AgentSlotDecision? DecisionOf(SlotOutput? output) => output switch
    {
        null => null,
        SlotOutput.Continued continued => new AgentSlotDecision.Continue(continued.Next),
        SlotOutput.Completed => new AgentSlotDecision.Complete(),
        SlotOutput.Failed { Refused: true } refused => new AgentSlotDecision.Refuse(refused.Node, refused.Reason),
        SlotOutput.Failed failed => new AgentSlotDecision.Fail(failed.Reason),
        SlotOutput.FannedOut fannedOut => new AgentSlotDecision.FanOut(Routes(fannedOut.Branches), fannedOut.Then.Node),
        SlotOutput.Delayed delayed => new AgentSlotDecision.Delay(delayed.Until, delayed.Then.Node) { For = delayed.For },
        SlotOutput.Suspended suspended => new AgentSlotDecision.Suspend(suspended.WaitKey, suspended.Deadline),
        SlotOutput.Proposed proposed => new AgentSlotDecision.Propose(proposed.Effect, proposed.Then.Node),
        SlotOutput.Spawning spawning => new AgentSlotDecision.StartChild(spawning.Child.Definition, spawning.Then.Node),
        SlotOutput.Governed governed => new AgentSlotDecision.Govern(
            governed.Effect, governed.ActionId, OutcomeOf(governed.Verdict), governed.Reason, governed.Then.Node),
        SlotOutput.AwaitingApproval asked => new AgentSlotDecision.AwaitApproval(asked.Effect, asked.ActionId, asked.ActionHash, asked.Required, asked.Deadline),
        SlotOutput.Forked forked => new AgentSlotDecision.Fork(Routes(forked.Branches), forked.Then.Node),
        SlotOutput.Released released => new AgentSlotDecision.Release(released.Until, released.Then.Node),
        SlotOutput.Held held => ChildReports.ChildOf(held.WaitKey) is { } child
            ? new AgentSlotDecision.WaitOn(null, child, held.Deadline)
            : new AgentSlotDecision.WaitOn(held.WaitKey, null, held.Deadline),
        SlotOutput.Paused paused => new AgentSlotDecision.Hold(
            AgentRuns.WaitReasonOf(paused.Reason), paused.Reason == HoldReason.BudgetExhausted ? null : paused.ControlId),
        SlotOutput.Ended ended => new AgentSlotDecision.End(StatusOf(ended.End), ended.Reasons) { NodeRan = ended.Node is not null },
        SlotOutput.RolledOver rolledOver => new AgentSlotDecision.RollOver(rolledOver.Segment),
        _ => throw new UnreachableException($"Unknown slot output {output.GetType().Name}."),
    };

    private static IReadOnlyList<AgentBranchRoute> Routes(IReadOnlyList<BranchRoute> branches)
        => [.. branches.Select(branch => new AgentBranchRoute(branch.Name, branch.Node))];

    private static AgentEffectOutcome OutcomeOf(EffectVerdict verdict) => verdict switch
    {
        EffectVerdict.Succeeded => AgentEffectOutcome.Succeeded,
        EffectVerdict.Denied => AgentEffectOutcome.Denied,
        EffectVerdict.Unknown => AgentEffectOutcome.Unknown,
        _ => throw new UnreachableException($"Unknown effect verdict {verdict}."),
    };

    private static AgentRunStatus StatusOf(RunEnd end) => end switch
    {
        RunEnd.Cancelled => AgentRunStatus.Cancelled,
        RunEnd.Drained => AgentRunStatus.Drained,
        RunEnd.LimitExceeded => AgentRunStatus.Failed,
        _ => throw new UnreachableException($"Unknown run end {end}."),
    };
}
