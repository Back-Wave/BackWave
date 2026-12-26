using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>What one slot does, decided only from its payload, the seed, and its parent's committed output.</summary>
internal abstract record SlotWork
{
    private SlotWork()
    {
    }

    /// <summary>Runs a node of the run's chain: the start node, a continued node, a delayed node, or a join.</summary>
    /// <param name="Node">The node to run.</param>
    /// <param name="State">The state it receives.</param>
    /// <param name="JoinOf">For a join, the pass-through slot that appended the branches.</param>
    /// <param name="Branches">For a join, the names of the branches it joins.</param>
    /// <param name="After">For the node after a governed effect, how the effect ended.</param>
    /// <param name="Due">For a delayed node, the time its delay ends.</param>
    /// <param name="Cursor">The loop passes the route to the node committed.</param>
    public sealed record RunNode(
        string Node, StateAddress State, Guid? JoinOf = null, IReadOnlyList<string>? Branches = null, SlotOutput.Governed? After = null,
        DateTimeOffset? Due = null, RouteCursor Cursor = default) : SlotWork
    {
        /// <summary>The route the node runs on: its node, its state, and its cursor.</summary>
        public Route Route => new(Node, State, Cursor);
    }

    /// <summary>Runs the one node of fan-out branch <paramref name="Branch"/>.</summary>
    public sealed record RunBranch(string Branch, string Node, StateAddress State) : SlotWork;

    /// <summary>A pass-through slot that appends the branches and the join of a committed fan-out.</summary>
    public sealed record Fork(IReadOnlyList<BranchRoute> Branches, Route Then) : SlotWork;

    /// <summary>
    /// A governed slot: it decides effect <paramref name="Effect"/> with <paramref name="Parameters"/>, which
    /// the slot <paramref name="ActionId"/> proposed, dispatches it when it is allowed, and appends the
    /// successor that runs <paramref name="Then"/>. With <paramref name="Approval"/>, it first takes the answer
    /// to the approval it asked for, times out, or waits on.
    /// </summary>
    public sealed record Govern(Guid ActionId, string Effect, JsonElement Parameters, Route Then, ApprovalWait? Approval = null) : SlotWork;

    /// <summary>A pass-through slot that appends the successor due at <paramref name="Until"/>.</summary>
    public sealed record Release(DateTimeOffset Until, Route Then) : SlotWork;

    /// <summary>
    /// A waiting slot: it takes a signal on <paramref name="WaitKey"/> or times out at
    /// <paramref name="Deadline"/>, and then runs <paramref name="Then"/>, or it holds.
    /// </summary>
    public sealed record Wait(string WaitKey, DateTimeOffset? Deadline, Route Then) : SlotWork;

    /// <summary>
    /// A slot that starts the child run its parent's node asked for, unless an earlier attempt did, and then waits
    /// for the child's end like <see cref="Wait"/>, and runs <paramref name="Then"/>.
    /// </summary>
    public sealed record StartChild(ChildRoute Child, Route Then) : SlotWork;

    /// <summary>The slot after the one that ended a child run: it reports how the child ended to the run above it.</summary>
    public sealed record Report : SlotWork;

    /// <summary>
    /// The slot that rolls the run over into a new segment: it continues the run in the segment with the
    /// committed output <paramref name="Resume"/> of its parent, and the new segment's root does the work that
    /// output says comes next.
    /// </summary>
    public sealed record RollOver(SlotOutput Resume) : SlotWork;

    /// <summary>
    /// A slot whose parent's committed output ended the run, or does not carry it on to this slot: a stale
    /// attempt of the parent appended it, then a retry completed, failed, or held; or a join whose fork ended
    /// without committing. It succeeds with no output and appends nothing.
    /// </summary>
    public sealed record NoOp : SlotWork;

    /// <summary>
    /// A slot whose work names <paramref name="Node"/>, which the deployed agent does not have: it fails the run
    /// there with <paramref name="Reason"/>, and does none of the work.
    /// </summary>
    public sealed record Refuse(string Node, StateAddress State, string Reason) : SlotWork;
}

/// <summary>
/// The approval a governed slot waits for: the answer to <paramref name="ActionHash"/>, until
/// <paramref name="Deadline"/>, of an effect that requires <paramref name="Required"/>.
/// </summary>
internal sealed record ApprovalWait(string ActionHash, DateTimeOffset Deadline, IReadOnlyList<string> Required);

/// <summary>The decisions of an agent run, as pure functions of committed data.</summary>
internal static class AgentRuns
{
    /// <summary>The due time of a slot that waits with no deadline: it runs only when a signal, a decision, or a release moves it.</summary>
    public static readonly DateTimeOffset NeverDue = DateTimeOffset.MaxValue;

    /// <summary>
    /// What slot <paramref name="slotId"/> does, from its payload, the seed, and its parent's committed output.
    /// A slot that output does not carry the run on to does nothing. A rerun slot does what the execution it
    /// takes the place of does, once the execution it reruns ended in <paramref name="rerunOf"/> other than a
    /// success, and nothing otherwise.
    /// </summary>
    public static SlotWork Resolve(Guid slotId, AgentSlot slot, AgentSeed seed, string startNode, SlotOutput? parentOutput, JobState? rerunOf = null)
        => slot switch
        {
            { Reruns: [var original, ..] } => RerunRules.RunsAgain(rerunOf)
                ? Resolve(original, slot with { Reruns = null }, seed, startNode, parentOutput)
                : new SlotWork.NoOp(),
            { Parent: { } parent, Branch: null } when slotId != NextOf(parent, parentOutput) => new SlotWork.NoOp(),
            _ => Resolve(slot, seed, startNode, parentOutput),
        };

    /// <summary>
    /// The work of a slot that starts at <paramref name="now"/>: a delayed node that a wake reached before its delay
    /// ends releases the delay again, so the node runs at its due time.
    /// </summary>
    public static SlotWork At(SlotWork work, DateTimeOffset now)
        => work is SlotWork.RunNode { Due: { } due } early && due > now ? new SlotWork.Release(due, early.Route) : work;

    /// <summary>
    /// <paramref name="work"/> with every node it names located in <paramref name="definition"/>, the agent this host
    /// deployed: a node of the agent stays, and a name a move maps becomes the node it maps to, so the slot's output
    /// records the current name. A name that locates no node is judged by <paramref name="routedBy"/>, the version
    /// whose host committed the route. When a later version committed it, as during a rolling deploy, a host of that
    /// version has the node, so the attempt throws and the slot retries. When an earlier version committed it, that
    /// version's node was renamed or removed, and a retry reads the same route, so the slot refuses the run at the
    /// first such name. At the same version, or for a route that records no version, the host cannot tell older code
    /// from newer: the attempt throws so that a host with the node can take the retry, and attempt
    /// <paramref name="attempt"/> refuses the run instead once it reaches <paramref name="maxAttempts"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A name locates no node, and a later version committed the route, or the same version or an unknown one did and
    /// <paramref name="attempt"/> is below <paramref name="maxAttempts"/> or <paramref name="maxAttempts"/> is null.
    /// </exception>
    public static SlotWork Place(SlotWork work, AgentDefinition definition, int? routedBy, int attempt, int? maxAttempts)
    {
        SlotWork.Refuse? refused = null;
        var placed = work switch
        {
            SlotWork.RunNode run => run with { Node = Locate(run.Node, run.State) },
            SlotWork.RunBranch branch => branch with { Node = Locate(branch.Node, branch.State) },
            SlotWork.Fork fork => fork with
            {
                Branches = [.. fork.Branches.Select(b => b with { Node = Locate(b.Node, b.State) })],
                Then = Then(fork.Then),
            },
            SlotWork.Govern govern => govern with { Then = Then(govern.Then) },
            SlotWork.Release release => release with { Then = Then(release.Then) },
            SlotWork.Wait wait => wait with { Then = Then(wait.Then) },
            SlotWork.StartChild start => start with { Then = Then(start.Then) },
            SlotWork.Report or SlotWork.RollOver or SlotWork.NoOp or SlotWork.Refuse => work,
            _ => throw new InvalidOperationException($"Unknown slot work {work.GetType().Name}."),
        };
        return refused ?? placed;

        Route Then(Route route) => route with { Node = Locate(route.Node, route.State) };

        string Locate(string node, StateAddress state)
        {
            if (definition.Locate(node) is { } current)
            {
                return current;
            }
            var missing = $"Its next position '{node}' is not in {(definition.IsGraph ? "graph" : "agent")} '{definition.Name}' (version {definition.Version})";
            var nodes = definition.IsGraph
                ? $"The deployed graph has: {string.Join(", ", definition.DeclaredNodeNames)}."
                : $"The agent has: {string.Join(", ", definition.DeclaredNodeNames)}.";
            var graphMove = $".Moved(\"{node}\", \"<new id>\") to the graph to continue runs parked at it";
            var move = $"[AgentNode(MovedFrom = [\"{node}\"])] to the node that replaces it";
            var mapByHand = $"map '{node}' to that node in its moved parameter";
            if (routedBy > definition.Version)
            {
                throw new InvalidOperationException(
                    $"{missing}, and version {routedBy} of the agent routed the run there. Only a host that runs version {routedBy} or later can run the step.");
            }
            if (routedBy < definition.Version)
            {
                refused ??= new SlotWork.Refuse(node, state, definition.IsGraph
                    ? $"{missing}. {nodes} Add {graphMove}."
                    : $"{missing}. {nodes} Add {move}. In an AgentDefinition built by hand, {mapByHand}.");
                return node;
            }
            if (maxAttempts is not { } ceiling || attempt < ceiling)
            {
                throw new InvalidOperationException(
                    $"{missing}. A host of the same version may have it, so the step retries, and its last attempt fails the run.");
            }
            refused ??= new SlotWork.Refuse(
                node, state,
                $"{missing}, and the step has used its {attempt} attempts. {nodes} " + (definition.IsGraph
                    ? $"If a deploy added '{node}', raise the graph's Version(...) in that deploy. If a deploy renamed or removed it, add {graphMove}."
                    : $"If a deploy added '{node}', raise [Agent(Version)] in that deploy. "
                        + $"If a deploy renamed or removed it, add {move}. In an AgentDefinition built by hand, raise its version, or {mapByHand}."));
            return node;
        }
    }

    /// <summary>
    /// The version of the agent that committed the routes a slot whose parent committed <paramref name="parentOutput"/>
    /// goes on from: the version that committed the output a hold or a roll-over carries, or else the parent's own.
    /// </summary>
    public static int? RoutedBy(SlotOutput? parentOutput) => parentOutput switch
    {
        SlotOutput.Paused paused => RoutedBy(paused.Resume),
        SlotOutput.RolledOver rolled => RoutedBy(rolled.Resume),
        _ => parentOutput?.RoutedBy,
    };

    /// <summary>
    /// The time a delay to <paramref name="until"/> ends: <paramref name="until"/> rounded up to a whole microsecond,
    /// the finest instant every store keeps (Postgres drops the rest). The due time a store keeps for the delay is then
    /// the time <see cref="At"/> compares with, so a slot due at it is never early, and the node never runs before
    /// <paramref name="until"/>.
    /// </summary>
    private static DateTimeOffset DueTime(DateTimeOffset until)
    {
        var over = until.UtcTicks % TimeSpan.TicksPerMicrosecond;
        return over == 0 ? until
            : until.UtcTicks > DateTimeOffset.MaxValue.UtcTicks - TimeSpan.TicksPerMicrosecond ? until.AddTicks(-over)
            : until.AddTicks(TimeSpan.TicksPerMicrosecond - over);
    }

    /// <summary>The join that the slot with <paramref name="lineage"/> feeds when it runs a fan-out branch, or null.</summary>
    public static Guid? JoinOf(SlotLineage lineage)
        => lineage.Resumes[^1].Slot is { Branch: not null, Parent: { } fork } ? LineageIds.Derive(fork, LineageIds.Join) : null;

    /// <summary>
    /// The join whose work the slot with <paramref name="lineage"/> does: the join itself, a slot that resumes it after a
    /// hold, or a rerun of it. Null for any other slot, such as the slot after the join.
    /// </summary>
    public static Guid? JoinWorkOf(SlotLineage lineage)
        => lineage.Resumes[^1].Slot is { Branch: null, Parent: { } fork } && LineageIds.Derive(fork, LineageIds.Join) is var join
            && (lineage.Original == join || lineage.Reran.Contains(join))
            ? join
            : null;

    /// <summary>The slot that <paramref name="output"/> of slot <paramref name="slotId"/> carries the run on to: its join after a fork, else its successor.</summary>
    public static Guid NextOf(Guid slotId, SlotOutput? output)
        => LineageIds.Derive(slotId, output is SlotOutput.Forked ? LineageIds.Join : LineageIds.Next);

    private static SlotWork Resolve(AgentSlot slot, AgentSeed seed, string startNode, SlotOutput? parentOutput)
        => (slot.Parent, slot.Branch, parentOutput) switch
        {
            (null, _, _) => new SlotWork.RunNode(startNode, seed.Input),
            (_, null, var resume) when slot.RollOver && RollsOver(resume) => new SlotWork.RollOver(resume!),
            (_, null, SlotOutput.RolledOver r) => Resolve(new AgentSlot(r.From), seed, startNode, r.Resume),
            (_, null, SlotOutput.Continued c) => new SlotWork.RunNode(c.Next, c.State, Cursor: c.Cursor),
            (_, null, SlotOutput.Released r) => new SlotWork.RunNode(r.Then.Node, r.Then.State, Due: r.Until, Cursor: r.Then.Cursor),
            (_, null, SlotOutput.FannedOut f) => new SlotWork.Fork(f.Branches, f.Then),
            (_, null, SlotOutput.Delayed d) => new SlotWork.Release(d.Until, d.Then),
            (_, null, SlotOutput.Suspended w) => new SlotWork.Wait(w.WaitKey, w.Deadline, w.Then),
            (_, null, SlotOutput.Held h) => new SlotWork.Wait(h.WaitKey, h.Deadline, h.Then),
            (var proposer, null, SlotOutput.Proposed p) => new SlotWork.Govern(proposer.Value, p.Effect, p.Parameters, p.Then),
            (_, null, SlotOutput.Governed g) => new SlotWork.RunNode(g.Then.Node, g.Then.State, After: g, Cursor: g.Then.Cursor),
            (_, null, SlotOutput.AwaitingApproval a) => new SlotWork.Govern(
                a.ActionId, a.Effect, a.Parameters, a.Then, new ApprovalWait(a.ActionHash, a.Deadline, a.Required)),
            (_, _, SlotOutput.Paused p) => Resolve(new AgentSlot(p.From, slot.Branch), seed, startNode, p.Resume),
            (_, null, SlotOutput.Spawning s) => new SlotWork.StartChild(s.Child, s.Then),
            (_, null, SlotOutput.Completed or SlotOutput.Failed or SlotOutput.Ended) when seed.Chain.Count > 0 => new SlotWork.Report(),
            (_, null, SlotOutput.Completed or SlotOutput.Failed or SlotOutput.Ended or null) => new SlotWork.NoOp(),
            (var fork, null, SlotOutput.Forked f) => new SlotWork.RunNode(f.Then.Node, f.Then.State, fork, [.. f.Branches.Select(b => b.Name)], Cursor: f.Then.Cursor),
            (_, { } name, SlotOutput.Forked f) when f.Branches.FirstOrDefault(b => b.Name == name) is { } branch
                => new SlotWork.RunBranch(name, branch.Node, branch.State),
            (_, not null, not SlotOutput.Forked) => new SlotWork.NoOp(),
            (var parent, _, _) => throw new InvalidOperationException(
                $"Agent run {seed.RunId}: slot parent {parent} committed nothing this slot can run from."),
        };

    /// <summary>
    /// The step a branch commits: a branch runs one node, so a node that neither completes nor fails fails
    /// its branch.
    /// </summary>
    public static NodeStep InBranch(string node, NodeStep step) => step is NodeStep.Complete or NodeStep.Fail
        ? step
        : new NodeStep.Fail($"Node '{node}' ran as a fan-out branch and returned {step.GetType().Name}. A branch node must complete or fail.");

    /// <summary>
    /// The output a node's slot commits for <paramref name="step"/>, with every state addressed under <paramref name="runKey"/>
    /// and each route's cursor beside it.
    /// </summary>
    public static SlotOutput Output(string node, StateAddress input, NodeStep step, byte[] runKey) => step switch
    {
        NodeStep.Continue c => new SlotOutput.Continued(node, c.Next, StateAddress.Of(runKey, c.State), c.Cursor),
        NodeStep.FanOut f => new SlotOutput.FannedOut(
            node,
            [.. f.Branches.Select(b => new BranchRoute(b.Name, b.Node, StateAddress.Of(runKey, b.State)))],
            new Route(f.Then, StateAddress.Of(runKey, f.ThenState), f.ThenCursor)),
        NodeStep.Delay d => new SlotOutput.Delayed(node, DueTime(d.Until), new Route(d.Next, StateAddress.Of(runKey, d.State), d.Cursor)) { For = d.For },
        NodeStep.Suspend w => new SlotOutput.Suspended(node, w.WaitKey, w.Deadline, new Route(node, StateAddress.Of(runKey, w.State), w.Cursor)),
        NodeStep.Effect e => new SlotOutput.Proposed(node, e.Name, e.Parameters, new Route(e.Then, StateAddress.Of(runKey, e.State), e.Cursor)),
        NodeStep.StartChild c => new SlotOutput.Spawning(
            node, new ChildRoute(c.Definition, StateAddress.Of(runKey, c.ChildState), c.Attributes), new Route(c.Then, StateAddress.Of(runKey, c.State), c.Cursor)),
        NodeStep.Complete c => new SlotOutput.Completed(node, StateAddress.Of(runKey, c.State)),
        NodeStep.Fail f => new SlotOutput.Failed(node, input, f.Reason) { Refused = f.Refused },
        _ => throw new InvalidOperationException($"Unknown node step {step.GetType().Name}."),
    };

    /// <summary>How a node-start decision ends the run, or null when the node runs.</summary>
    public static RunEnd? EndOf(AgentControlDecision decision) => decision.Mode switch
    {
        AgentControlMode.Cancel => RunEnd.Cancelled,
        AgentControlMode.Drain => RunEnd.Drained,
        _ => null,
    };

    /// <summary>
    /// True when a node's output needs the one due-now successor that carries the run on, or, when it ends a
    /// child run (<paramref name="isChild"/>), reports the child's end.
    /// </summary>
    public static bool AppendsSuccessor(SlotOutput output, bool isChild = false)
        => output is SlotOutput.Continued or SlotOutput.FannedOut or SlotOutput.Delayed or SlotOutput.Suspended or SlotOutput.Proposed
            or SlotOutput.Governed or SlotOutput.Spawning
           || (isChild && output is SlotOutput.Completed or SlotOutput.Failed or SlotOutput.Ended);

    /// <summary>What the start slot of <paramref name="lineage"/> does once its child runs: it waits for the child's end, then runs the node after it.</summary>
    public static SlotWork.Wait WaitFor(SlotLineage lineage, SlotWork.StartChild start)
        => new(ChildReports.WaitKey(ChildReports.ChildRunId(lineage.Original)), null, start.Then);

    /// <summary>
    /// The step a node's child start becomes before it commits: a failure when the chain would hold more than
    /// <see cref="NodeResult{TState}.StartChild.MaxDepth"/> runs, or the child's added attributes change an
    /// inherited one or make too many; otherwise the start with the child's attributes in full. Any other step
    /// is unchanged.
    /// </summary>
    public static NodeStep Admit(AgentSeed seed, string node, NodeStep step)
    {
        const int MaxDepth = NodeResult<object>.StartChild.MaxDepth;
        if (step is not NodeStep.StartChild start)
        {
            return step;
        }
        if (seed.Chain.Count + 2 > MaxDepth)
        {
            return new NodeStep.Fail($"Node '{node}' started a child run {seed.Chain.Count + 1} levels below the first run, and a chain holds at most {MaxDepth} runs.");
        }
        try
        {
            return start with { Attributes = ScopeAttributes.FromSeed(seed.Attributes).Extend(start.Attributes) };
        }
        catch (ArgumentException invalid)
        {
            return new NodeStep.Fail($"Node '{node}' returned an invalid result. {invalid.Message}");
        }
    }

    /// <summary>
    /// True when a Disable or a Quarantine can hold a slot that does <paramref name="work"/> and keep every id the run
    /// listed past that slot.
    /// </summary>
    public static bool HoldKeepsListedIds(SlotWork work) => work is not SlotWork.Fork;

    /// <summary>
    /// True when a slot that committed <paramref name="output"/> only passed the run through: it held a wait,
    /// released a delay, held for a control, or waits for an approval. The controls that name such a slot apply
    /// at the slot after it too.
    /// </summary>
    public static bool PassesThrough(SlotOutput? output)
        => output is SlotOutput.Held or SlotOutput.Released or SlotOutput.Paused or SlotOutput.AwaitingApproval or SlotOutput.RolledOver;

    /// <summary>True when a slot's committed output carries the run on to the slot it appended.</summary>
    public static bool CarriesTheRunOn(SlotOutput? output)
        => output is SlotOutput.Continued or SlotOutput.FannedOut or SlotOutput.Delayed or SlotOutput.Forked or SlotOutput.Released
            or SlotOutput.Suspended or SlotOutput.Held or SlotOutput.Paused or SlotOutput.Proposed or SlotOutput.Governed
            or SlotOutput.AwaitingApproval or SlotOutput.Spawning or SlotOutput.RolledOver;

    /// <summary>
    /// True when the run goes on from a slot whose committed output is <paramref name="output"/>, null when it committed
    /// none, to its successor <paramref name="successor"/>: the output carries the run on, or the successor is the root
    /// of the segment the slot rolled the run over into.
    /// </summary>
    private static bool GoesOn(SlotOutput? output, AgentSlot successor) => CarriesTheRunOn(output) || successor.Continues is not null;

    /// <summary>
    /// True when the run may roll over into a new segment after a node committed <paramref name="output"/>: the
    /// node carried the run on along its main line, and the work that comes next reads only the states the
    /// output names (<see cref="StatesOf"/>).
    /// </summary>
    public static bool RollsOver(SlotOutput? output)
        => output is SlotOutput.Continued or SlotOutput.FannedOut or SlotOutput.Delayed or SlotOutput.Suspended or SlotOutput.Proposed
            or SlotOutput.Spawning;

    /// <summary>
    /// True when a node's slot rolls the run over after it committed <paramref name="output"/>: the run started at least
    /// <paramref name="nodesPerSegment"/> node executions since its segment started.
    /// </summary>
    public static bool RollOverDue(SlotOutput output, int nodesPerSegment)
        => RollsOver(output) && output.Nodes - output.SegmentStart >= nodesPerSegment;

    /// <summary>The addresses of the states the work after <paramref name="output"/> reads: the ones a roll-over copies into the new segment.</summary>
    public static IReadOnlyList<StateAddress> StatesOf(SlotOutput output) => output switch
    {
        SlotOutput.Continued c => [c.State],
        SlotOutput.FannedOut f => [.. f.Branches.Select(b => b.State), f.Then.State],
        SlotOutput.Delayed d => [d.Then.State],
        SlotOutput.Suspended w => [w.Then.State],
        SlotOutput.Proposed p => [p.Then.State],
        SlotOutput.Spawning s => [s.Child.State, s.Then.State],
        _ => throw new InvalidOperationException($"A run does not roll over after a {output.GetType().Name} output."),
    };

    /// <summary>
    /// The slot that rolls the run over after node slot <paramref name="slotId"/>, in place of its successor: it has
    /// the successor's id, so a stale attempt of the node that appends the successor instead finds it there.
    /// </summary>
    public static NewJob RollOverSlot(Guid slotId, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset due)
        => Successor(slotId, rawSeed, queue, tags, due) with { Payload = AgentSlot.Payload(slotId, rawSeed, rollOver: true) };

    /// <summary>The root slot of the segment that roll-over slot <paramref name="rollOverId"/> continues the run in, which continues from the output at <paramref name="continues"/>.</summary>
    public static NewJob SegmentRoot(Guid rollOverId, StateAddress continues, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset due)
        => new(LineageIds.Derive(rollOverId, LineageIds.Next), AgentSlot.WireName, AgentSlot.Payload(rollOverId, rawSeed, continues: continues), queue, due)
        {
            Tags = tags,
        };

    /// <summary>
    /// The one successor of <paramref name="slotId"/>, due at <paramref name="due"/>, gated on its success, with a lineage id.
    /// The successor of a slot of fan-out branch <paramref name="branch"/> runs that branch.
    /// </summary>
    public static NewJob Successor(Guid slotId, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset due, string? branch = null)
        => new(LineageIds.Derive(slotId, LineageIds.Next), AgentSlot.WireName, AgentSlot.Payload(slotId, rawSeed, branch), queue, due)
        {
            Parents = [slotId],
            Mode = DependencyMode.OnSuccess,
            Tags = tags,
        };

    /// <summary>
    /// The successor of join <paramref name="joinId"/> that a control held a branch at: it joins again once the join and
    /// <paramref name="held"/>, the slot that runs that branch, ended, however they ended, and waits there for the next
    /// branch still held.
    /// </summary>
    public static NewJob JoinAfter(Guid joinId, Guid held, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset now)
        => Successor(joinId, rawSeed, queue, tags, now) with { Parents = [joinId, held], Mode = DependencyMode.OnAnyTerminal };

    /// <summary>
    /// The output of a slot that control <paramref name="controlId"/> held, with <paramref name="nodes"/> node executions
    /// before it: its successor does the work of the slot this one does, from the output that slot continues from.
    /// </summary>
    public static SlotOutput.Paused Paused(HoldReason reason, Guid controlId, AgentSlot slot, SlotOutput? parentOutput, int nodes)
    {
        var (from, resume) = parentOutput is SlotOutput.Paused paused ? (paused.From, paused.Resume) : (slot.Parent, parentOutput);
        return new SlotOutput.Paused(reason, controlId, from, resume) { Nodes = nodes, SegmentStart = SlotOutput.SegmentStartAfter(parentOutput) };
    }

    /// <summary>
    /// The slot that reruns <paramref name="of"/>, which <paramref name="slot"/> describes: gated on it ending in
    /// any terminal state, from the same parent and, for a segment's root, the same output it continues from, with
    /// <paramref name="of"/> added to the executions it reruns.
    /// </summary>
    public static NewJob RerunSlot(Guid of, AgentSlot slot, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset due)
        => new(LineageIds.Rerun(of), AgentSlot.WireName, AgentSlot.Payload(slot.Parent, rawSeed, reruns: [.. slot.Reruns ?? [], of], continues: slot.Continues), queue, due)
        {
            Parents = [of],
            Mode = DependencyMode.OnAnyTerminal,
            Tags = tags,
        };

    /// <summary>
    /// What a fan-out pass-through slot appends in one append: one slot per branch, gated on its success,
    /// and the join, gated on the fork and every branch ending in any terminal state. The fork appends before
    /// its outcome commits, and a branch cancelled while it waits for the fork ends at once, so the join waits
    /// on the fork too: it reads the fork's committed output.
    /// </summary>
    public static IReadOnlyList<NewJob> ForkMembers(
        Guid forkId, IReadOnlyList<BranchRoute> branches, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset now)
    {
        var members = new List<NewJob>(branches.Count + 1);
        foreach (var branch in branches)
        {
            members.Add(new NewJob(LineageIds.Branch(forkId, branch.Name), AgentSlot.WireName, AgentSlot.Payload(forkId, rawSeed, branch.Name), queue, now)
            {
                Parents = [forkId],
                Mode = DependencyMode.OnSuccess,
                Tags = tags,
            });
        }
        members.Add(new NewJob(LineageIds.Derive(forkId, LineageIds.Join), AgentSlot.WireName, AgentSlot.Payload(forkId, rawSeed), queue, now)
        {
            Parents = [forkId, .. members.Select(m => m.JobId)],
            Mode = DependencyMode.OnAnyTerminal,
            Tags = tags,
        });
        return members;
    }

    /// <summary>How a branch ended, from its slot's terminal state and committed output.</summary>
    public static BranchResult BranchResultOf(JobRecord branch, SlotOutput? output) => (branch.State, output) switch
    {
        (JobState.Succeeded, SlotOutput.Completed c) => new BranchResult.Completed(c.State),
        (JobState.Succeeded, SlotOutput.Failed f) => new BranchResult.Failed(f.Reason),
        (JobState.DeadLettered or JobState.Quarantined, _) => new BranchResult.Failed($"The branch ended {branch.State}: {branch.TerminalCause}"),
        (JobState.Cancelled, _) or (JobState.Succeeded, SlotOutput.Ended) => new BranchResult.Skipped(),
        _ => throw new InvalidOperationException($"Branch slot {branch.JobId} is {branch.State} with output {output?.GetType().Name}, which a join cannot read."),
    };

    /// <summary>The root slot of <paramref name="graph"/> and the seed of its run, or null when the workflow is not an agent run.</summary>
    public static (JobRecord Root, AgentSeed Seed)? Root(WorkflowGraph graph)
        => Root(graph.Members, graph.Edges.Select(e => e.Child).ToHashSet());

    public static (JobRecord Root, AgentSeed Seed)? Root(IEnumerable<JobRecord> members, IReadOnlySet<Guid> gated)
        => members.Where(m => m.WireName == AgentSlot.WireName && !gated.Contains(m.JobId)).MinBy(m => m.Sequence) is { } root
            ? (root, JsonSerializer.Deserialize(AgentSlot.RawSeed(root.Payload), AgentJson.Default.AgentSeed)!)
            : null;

    /// <summary>
    /// The run's index rows: its scope attributes and the reserved keys that find it by run, deployment,
    /// definition, each capability its agent declared, each run above it, and as one of every run.
    /// </summary>
    public static IReadOnlyList<RunAttribute> IndexRows(AgentSeed seed)
        =>
        [
            .. seed.Attributes.Select(pair => new RunAttribute(pair.Key, pair.Value)),
            new(ReservedKeys.Run, seed.RunId.ToString("D")),
            new(ReservedKeys.Deployment, seed.Deployment),
            new(ReservedKeys.Definition, seed.Definition),
            .. seed.Capabilities.Select(capability => new RunAttribute(ReservedKeys.Capability, capability)),
            .. seed.Chain.Select(above => new RunAttribute(ReservedKeys.Ancestor, above.RunId.ToString("D"))),
            new(ReservedKeys.All, "*"),
        ];

    /// <summary>
    /// The facts the controls match <paramref name="seed"/>'s run on, at slot <paramref name="execution"/>, with
    /// <paramref name="lineage"/>, or before the run has a slot.
    /// </summary>
    public static ControlSubject Subject(AgentSeed seed, Guid? execution, SlotLineage? lineage)
        => new(
            seed.RunId, execution, lineage?.Executions ?? new HashSet<Guid>(), lineage?.AfterAWait ?? new HashSet<Guid>(), seed.Deployment, seed.Definition,
            seed.Attributes, seed.Capabilities, seed.StartEpoch)
        {
            Chain = seed.Chain,
        };

    /// <summary>The Keyed Tags every slot of the run carries: its scope attributes, for display only.</summary>
    public static JobTags Tags(AgentSeed seed) => JobTags.From(seed.Attributes.Select(pair => JobTag.Keyed(pair.Key, pair.Value)));

    /// <summary>
    /// The run's status, history, and latest state from its slots by id, each with its payload and committed
    /// output. The walk follows the run's chain from <paramref name="walkFrom"/>: a fork's branches come after it, by their
    /// committed order, and the chain goes on at its join. It goes on only from a slot whose committed output
    /// carries the run on, so a successor that a stale attempt appended is ignored. It also goes on from a roll-over
    /// slot to the root of the segment it created, committed or not. A slot that ended other than in success goes on
    /// at its rerun slot when one was appended. The Core workflow status is never read.
    /// A run that waits for a signal while one of the <paramref name="active"/> controls holds it at its waiting
    /// slot waits for the lift or the release instead.
    /// </summary>
    public static RunProjection Project(
        AgentSeed seed, string startNode, Guid walkFrom, IReadOnlyDictionary<Guid, RunSlot> slots, DateTimeOffset now,
        IReadOnlyCollection<ControlRow> active)
    {
        var history = new List<AgentNodeExecution>();
        var pending = new List<AgentNodeExecution>();
        var current = slots[walkFrom];
        var nodes = ParentOutputOf(slots, current)?.Nodes ?? 0;
        var state = (current.Continued is SlotOutput.RolledOver rolled ? ChangedStateOf(rolled.Resume) : null) ?? seed.Input;
        var stateSlot = walkFrom;
        HoldReason? branchHold = null;
        DateTimeOffset? branchHeldSince = null;
        SlotWork work;
        var (resumeAt, nothingBeforeCanChange, endsBeforeAPurgedSegment) = (walkFrom, true, false);
        while (true)
        {
            var parent = ParentOutputOf(slots, current);
            var parentCountsEveryNodeSoFar = nodes == (parent?.Nodes ?? 0);
            if (nothingBeforeCanChange && parentCountsEveryNodeSoFar)
            {
                resumeAt = current.Job.JobId;
            }
            var rerunOf = current.Payload.Reruns is [.., var of] ? of : (Guid?)null;
            work = Resolve(current.Job.JobId, current.Payload, seed, startNode, parent, rerunOf is { } gate ? slots[gate].Job.State : null);
            if (work is SlotWork.StartChild start)
            {
                work = WaitFor(LineageOf(current.Job.JobId, current.Payload, current.Job.State, slots), start);
            }
            if (work is SlotWork.RunNode { Due: { } due } early && current.Output is SlotOutput.Released)
            {
                work = new SlotWork.Release(due, early.Route);
            }
            if (work is SlotWork.RunNode run)
            {
                Record(current, new AgentNodeExecution(current.Job.JobId, run.Node, RerunOf: rerunOf ?? SlotOutput.RerunAfter(parent)?.Of));
            }
            else if (work is SlotWork.Wait woke && (current.Output is not (null or SlotOutput.Held) || !current.Job.State.IsTerminal()))
            {
                Record(current, new AgentNodeExecution(current.Job.JobId, woke.Then.Node));
            }
            else if (work is SlotWork.Fork fork && !current.Job.State.IsTerminal())
            {
                pending.AddRange(fork.Branches.Select(b => new AgentNodeExecution(LineageIds.Branch(current.Job.JobId, b.Name), b.Node, b.Name)));
                pending.Add(new AgentNodeExecution(LineageIds.Derive(current.Job.JobId, LineageIds.Join), fork.Then.Node));
            }
            else if (work is SlotWork.Release release && !current.Job.State.IsTerminal())
            {
                pending.Add(new AgentNodeExecution(LineageIds.Derive(current.Job.JobId, LineageIds.Next), release.Then.Node));
            }
            if (current.Output is { } committed and not SlotOutput.Paused)
            {
                nodes = committed.Nodes;
            }
            if (ChangedStateOf(current.Output) is { } set)
            {
                (state, stateSlot) = (set, current.Job.JobId);
            }
            var everyBranchEnded = true;
            if (current.Output is SlotOutput.Forked f)
            {
                (branchHold, branchHeldSince) = (null, null);
                foreach (var branch in f.Branches)
                {
                    var id = LineageIds.Branch(current.Job.JobId, branch.Name);
                    var branchEnded = false;
                    while (slots.TryGetValue(id, out var branchSlot))
                    {
                        Record(branchSlot, new AgentNodeExecution(id, branch.Node, branch.Name));
                        if (branchSlot.Output is not SlotOutput.Paused paused)
                        {
                            branchEnded = branchSlot.Job.State.IsTerminal();
                            break;
                        }
                        id = NextOf(id, paused);
                        if (branchHold is null && slots.TryGetValue(id, out var resumes) && resumes.Job is { State: JobState.Scheduled, Attempt: 0 }
                            && resumes.Job.DueTime > now)
                        {
                            (branchHold, branchHeldSince) = (paused.Reason, branchSlot.Job.TerminalAt);
                        }
                    }
                    everyBranchEnded &= branchEnded;
                }
            }
            nothingBeforeCanChange &= current.Job.State.IsTerminal() && everyBranchEnded;
            if (current.Job.State is JobState.Cancelled or JobState.DeadLettered or JobState.Quarantined
                && slots.TryGetValue(LineageIds.Rerun(current.Job.JobId), out var rerun))
            {
                current = rerun;
                continue;
            }
            var next = NextOf(current.Job.JobId, current.Output);
            if (!slots.TryGetValue(next, out var successor) || !GoesOn(current.Output, successor.Payload))
            {
                endsBeforeAPurgedSegment = successor is null && current.Output is SlotOutput.RolledOver;
                break;
            }
            current = successor;
        }

        var last = current.Job;
        var parentOutput = ParentOutputOf(slots, current);
        var delayed = work is SlotWork.RunNode && parentOutput is SlotOutput.Released;
        var (status, reason, wait) = (last.State, current.Output) switch
        {
            (JobState.Succeeded, SlotOutput.Completed) => (AgentRunStatus.Completed, null, null),
            (JobState.Succeeded, SlotOutput.Failed f) => (AgentRunStatus.Failed, f.Reason, null),
            (JobState.Succeeded, SlotOutput.Ended { End: RunEnd.LimitExceeded } e) => (AgentRunStatus.Failed, string.Join(" ", e.Reasons), null),
            (JobState.Succeeded, SlotOutput.Ended e) => (e.End == RunEnd.Drained ? AgentRunStatus.Drained : AgentRunStatus.Cancelled, null, null),
            (JobState.DeadLettered or JobState.Quarantined, _) => (AgentRunStatus.Failed,
                $"{work switch { SlotWork.RunNode n => $"Node '{n.Node}'", SlotWork.Govern g => $"The governed step of effect '{g.Effect}'", _ => "A pass-through slot" }} ended {last.State}: {last.TerminalCause}", null),
            (JobState.Cancelled, _) => (AgentRunStatus.Cancelled, (string?)null, (AgentWait?)null),
            (JobState.Scheduled, _) when delayed && last.Attempt == 0 && last.DueTime > now
                => (AgentRunStatus.Waiting, null, new AgentWait(AgentWaitReason.Delay, last.DueTime)),
            (JobState.Scheduled, null) when parentOutput is SlotOutput.Paused paused && last.Attempt == 0 && last.DueTime > now
                => (AgentRunStatus.Waiting, null, HeldBy(paused.Reason)),
            (JobState.Scheduled, null) when work is SlotWork.Wait waiting && parentOutput is SlotOutput.Held && last.Attempt == 0 && last.DueTime > now
                => (AgentRunStatus.Waiting, null, ChildReports.ChildOf(waiting.WaitKey) is { } child
                    ? new AgentWait(AgentWaitReason.Child, null) { ChildRunId = child, ExecutionId = last.JobId }
                    : new AgentWait(AgentWaitReason.Signal, waiting.Deadline, waiting.WaitKey) { ExecutionId = last.JobId }),
            (JobState.Scheduled, null) when parentOutput is SlotOutput.AwaitingApproval asked && last.Attempt == 0 && last.DueTime > now
                => (AgentRunStatus.Waiting, null, new AgentWait(AgentWaitReason.Approval, asked.Deadline, Approvals.WaitKey(asked.ActionHash))
                {
                    Approval = new AgentPendingApproval(asked.ActionId, asked.Effect, asked.ActionHash, asked.Parameters) { RequiredCapabilities = asked.Required },
                    ExecutionId = last.JobId,
                }),
            _ => (AgentRunStatus.Running, null, null),
        };
        var waitingSince = wait is not null && current.Payload.Parent is { } putInWait && slots.TryGetValue(putInWait, out var from) ? from.Job.TerminalAt : null;
        // A branch node cannot propose an effect, so a budget never holds a branch: only the main line has a budget hold.
        var budgetHeldAt = wait?.Reason == AgentWaitReason.BudgetExhausted && current.Continued is null && current.Payload.Parent is { } pausedAt
            && slots.TryGetValue(pausedAt, out var heldSlot)
            ? heldSlot
            : null;
        if (status == AgentRunStatus.Running && branchHold is { } heldBranch)
        {
            (status, wait, waitingSince) = (AgentRunStatus.Waiting, HeldBy(heldBranch), branchHeldSince);
        }
        if (wait is { Reason: AgentWaitReason.Signal or AgentWaitReason.Approval or AgentWaitReason.Child }
            && AgentControlRules.HoldOf(
                ControlPoint.NodeStart,
                Subject(seed, last.JobId, LineageOf(last.JobId, current.Payload, last.State, slots)),
                active)
                is { } hold)
        {
            wait = wait with { Reason = HeldBy(hold.Reason).Reason, Until = null };
        }
        var endedAt = status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained ? last.TerminalAt : null;
        return new RunProjection(
            status, reason, wait, state, stateSlot, history, pending, nodes, endedAt, waitingSince)
        {
            Tip = current.Job,
            ResumeAt = resumeAt,
            EndsBeforeAPurgedSegment = endsBeforeAPurgedSegment,
            BudgetHeldAt = budgetHeldAt,
        };

        void Record(RunSlot slot, AgentNodeExecution execution)
        {
            if (!slot.Job.State.IsTerminal())
            {
                pending.Add(execution);
            }
            else if (RanNode(slot.Job, slot.Output))
            {
                history.Add(execution with { Node = NodeOf(slot.Output) ?? execution.Node });
                nodes++;
            }
        }
    }

    /// <summary>
    /// Whether the slot of <paramref name="job"/> ran its node: it ended after an attempt, with no committed output, as a
    /// dead letter or a cancel between attempts, or with <paramref name="output"/> naming the node it ran.
    /// </summary>
    public static bool RanNode(JobRecord job, SlotOutput? output)
        => job.State.IsTerminal() && job.Attempt > 0 && (output is null || NodeOf(output) is not null);

    /// <summary>
    /// The node that a slot which committed <paramref name="output"/> ran, or null for an output that records none: a
    /// pass-through, a hold, a refusal, or an end before the node ran. A slot that a move placed ran the node the move
    /// maps to, not the name its parent's route committed.
    /// </summary>
    public static string? NodeOf(SlotOutput? output) => output switch
    {
        SlotOutput.Continued c => c.Node,
        SlotOutput.Completed c => c.Node,
        SlotOutput.Failed { Refused: true } => null,
        SlotOutput.Failed f => f.Node,
        SlotOutput.FannedOut f => f.Node,
        SlotOutput.Delayed d => d.Node,
        SlotOutput.Suspended w => w.Node,
        SlotOutput.Proposed p => p.Node,
        SlotOutput.Spawning s => s.Node,
        SlotOutput.Ended e => e.Node,
        _ => null,
    };

    private static StateAddress? ChangedStateOf(SlotOutput? output) => output switch
    {
        SlotOutput.Continued c => c.State,
        SlotOutput.Completed c => c.State,
        SlotOutput.FannedOut f => f.Then.State,
        SlotOutput.Delayed d => d.Then.State,
        SlotOutput.Suspended w => w.Then.State,
        SlotOutput.Proposed p => p.Then.State,
        SlotOutput.Governed g => g.Then.State,
        SlotOutput.AwaitingApproval a => a.Then.State,
        SlotOutput.Spawning c => c.Then.State,
        _ => null,
    };

    /// <summary>
    /// The committed output <paramref name="slot"/> continues from: the one a segment's root carries, else its
    /// parent's, or null for the run's root or a parent in a purged segment.
    /// </summary>
    private static SlotOutput? ParentOutputOf(IReadOnlyDictionary<Guid, RunSlot> slots, RunSlot slot)
        => slot.Continued ?? (slot.Payload.Parent is { } parent && slots.TryGetValue(parent, out var from) ? from.Output : null);

    private static AgentWait HeldBy(HoldReason reason) => new(WaitReasonOf(reason), null);

    public static AgentWaitReason WaitReasonOf(HoldReason reason) => reason switch
    {
        HoldReason.Quarantined => AgentWaitReason.Quarantined,
        HoldReason.BudgetExhausted => AgentWaitReason.BudgetExhausted,
        _ => AgentWaitReason.Paused,
    };

    /// <summary>The lineage of slot <paramref name="id"/> from every committed slot of its kept segments: a slot they lack was purged.</summary>
    public static SlotLineage LineageOf(Guid id, AgentSlot slot, JobState state, IReadOnlyDictionary<Guid, RunSlot> slots)
        => ((LineageWalk.Known)SlotLineage.Walk(id, slot, state, slots, purged: _ => true)).Lineage;
}

/// <summary>
/// One slot of a run as committed: its job, its payload, its output when it succeeded with one, and, for the root
/// of a later segment, the output it continues from.
/// </summary>
internal sealed record RunSlot(JobRecord Job, AgentSlot Payload, SlotOutput? Output, SlotOutput? Continued = null);

/// <summary>
/// The latest slot of fan-out branch <paramref name="Name"/>, with its committed output, and the hold of the slot
/// before it when a control held the branch.
/// </summary>
internal sealed record BranchTip(string Name, JobRecord Slot, SlotOutput? Output, SlotOutput.Paused? HeldBy);

/// <summary>The run index keys BackWave writes at run start. They start with <c>$</c>, so no scope attribute can collide.</summary>
internal static class ReservedKeys
{
    public const string Run = RunAttribute.RunKey;

    public const string Deployment = "$deployment";

    public const string Definition = "$definition";

    public const string Capability = "$cap";

    public const string Ancestor = "$ancestor";

    public const string All = "$all";
}

internal sealed record RunProjection(
    AgentRunStatus Status, string? FailureReason, AgentWait? Wait, StateAddress State, Guid StateSlot, IReadOnlyList<AgentNodeExecution> History,
    IReadOnlyList<AgentNodeExecution> Pending, int Nodes, DateTimeOffset? EndedAt, DateTimeOffset? WaitingSince)
{
    public required JobRecord Tip { get; init; }

    public required Guid ResumeAt { get; init; }

    public bool EndsBeforeAPurgedSegment { get; init; }

    /// <summary>The slot whose governed step a budget holds the run at, while the run waits for a budget; else null.</summary>
    public RunSlot? BudgetHeldAt { get; init; }
}
