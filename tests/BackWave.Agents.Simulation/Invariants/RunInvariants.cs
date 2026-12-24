using System.Text.Json;
using BackWave.Agents.Simulation.Agents;
using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

/// <param name="Subject">What the finding is about: a slot's lineage path, a run, or a signal.</param>
internal sealed record Finding(InvariantId Invariant, string Subject, string Detail);

/// <summary>
/// The run invariants, as checks of one snapshot against the record of what the processes saw. They run after
/// every step, in the order of <see cref="InvariantId"/>, and the first finding stops the simulation.
/// <see cref="Quiescent"/> adds the one check that holds only once nothing is left to run.
/// </summary>
internal sealed class RunInvariants(DateTimeOffset never, Func<Guid, string> pathOf)
{
    private readonly Dictionary<Guid, byte[]> _outputs = [];
    private readonly Dictionary<(Guid Segment, string Address), byte[]> _states = [];
    private int _ledgerChecked;
    private int _reportsChecked;

    public Finding? After(Snapshot snapshot, SimRecord record)
        => SingleCommit(snapshot, record)
           ?? ContinuationNotLost(snapshot, record)
           ?? NoWorkAfterTerminalOrCancel(snapshot, record)
           ?? WaitingNeedsNoWorker(snapshot, record)
           ?? SignalNotLost(snapshot, record)
           ?? NoOverwrite(snapshot);

    /// <summary>
    /// The checks that hold only once nothing is left to run.
    /// <list type="bullet">
    /// <item>NoSilentStuck: every run has ended, or waits for a signal with no deadline and no unconsumed signal on
    /// its key. A run still running, or waiting for anything else, is stuck.</item>
    /// <item>NodeCountMatchesHistory: every run reads as many node executions as its history lists.</item>
    /// <item>MarkedRunKeepsNoLiveSlot: a segment that a cancel marked refuses every signal and append, so it keeps no
    /// live slot, also when the cancel was lifted after the mark. A run whose current segment is marked, or that has a
    /// mark and a cancel still open, does not read Waiting or Running. A marked segment refuses the roll-over too, so no
    /// segment continues after its mark, and a mark on an earlier segment, once the cancel is lifted, leaves the run
    /// going on. A run with a mark that reads ended keeps no live slot in any segment.</item>
    /// </list>
    /// </summary>
    public Finding? Quiescent(Snapshot snapshot, IReadOnlyList<AgentRun?> runs, SimRecord record)
    {
        foreach (var view in snapshot.Runs)
        {
            var run = runs[view.Index];
            var settled = run?.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained
                || (run is { Status: AgentRunStatus.Waiting, Wait: { Reason: AgentWaitReason.Signal, Until: null, WaitKey: var key } }
                    && !view.Signals.Any(s => s.ConsumedBy is null && s.WaitKey == key && (s.ExpiresAt is null || s.ExpiresAt > snapshot.Now)));
            if (!settled)
            {
                return new(InvariantId.NoSilentStuck, $"r{view.Index}", $"r{view.Index} is {run?.Status.ToString() ?? "gone"} {run?.Wait} with nothing left to run");
            }
        }
        foreach (var view in snapshot.Runs)
        {
            if (runs[view.Index] is { } read && read.Totals.NodeExecutions != read.History.Count)
            {
                return new(InvariantId.NodeCountMatchesHistory, $"r{view.Index}",
                    $"r{view.Index} is {read.Status} with {read.Totals.NodeExecutions} node executions, and its history lists {read.History.Count}");
            }
        }
        foreach (var view in snapshot.Runs)
        {
            if (record.ContinuedAfterTheirMark.Where(c => view.Segments.Contains(c.Segment)).ToList() is [(var left, var line), ..])
            {
                return new(InvariantId.MarkedRunKeepsNoLiveSlot, $"r{view.Index}",
                    $"segment {view.Segments.ToList().IndexOf(left)} of r{view.Index} rolled over at trace line {line}, after a cancel marked it");
            }
            var marked = view.Segments.Where(record.CancelledWorkflows.Contains).ToHashSet();
            var openCancel = record.Controls.Any(c => c.Run == view.Index
                && c is { Verb: ControlVerb.Cancel, Action: ControlAction.Applied, Execution: null } && EndedAt(c.ControlId, record) is null);
            var mustEnd = marked.Contains(view.Segments[^1]) || (marked.Count > 0 && openCancel);
            var status = runs[view.Index]!.Status;
            var goesOn = status is AgentRunStatus.Waiting or AgentRunStatus.Running;
            var live = view.Slots.Values.FirstOrDefault(slot
                => (marked.Contains(slot.Job.WorkflowId!.Value) || (marked.Count > 0 && !goesOn)) && !slot.Job.State.IsTerminal());
            if (live is not null || (mustEnd && goesOn))
            {
                var slot = live is null ? "" : $", and {pathOf(live.Job.JobId)} is {live.Job.State}";
                return new(InvariantId.MarkedRunKeepsNoLiveSlot, $"r{view.Index}",
                    $"a cancel marked r{view.Index}, so it refuses every signal and append, yet it reads {status}{slot}, with nothing left to run");
            }
        }
        return null;
    }

    /// <summary>
    /// SingleCommit: a slot commits at most one success, and every node run, of any attempt, runs the node and
    /// state that its parent's committed output routes it to, and a node after a delay runs no earlier than the
    /// delay's end. A join sees each branch as the branch committed it. A segment's root reads it in its own
    /// segment, so it may run before the roll-over slot commits. The route is read here from the output itself, not
    /// through the code the slots run.
    /// </summary>
    private Finding? SingleCommit(Snapshot snapshot, SimRecord record)
    {
        if (record.Reports.Where(r => r is { Applied: true, Outcome: JobOutcome.Success }).GroupBy(r => r.JobId).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            return new(InvariantId.SingleCommit, pathOf(twice.Key), $"{pathOf(twice.Key)} committed {twice.Count()} successes");
        }
        for (; _ledgerChecked < record.Ledger.Count; _ledgerChecked++)
        {
            var row = record.Ledger[_ledgerChecked];
            var run = snapshot.RunOf(row.SlotId)!;
            var slot = run.Slots[row.SlotId].Payload;
            var parentOutput = run.Slots[row.SlotId].Continued;
            if (slot is { Continues: null, Parent: { } parent })
            {
                if (record.Committed(parent) is not { } committed || committed.Line > row.Line)
                {
                    return new(InvariantId.SingleCommit, row.Path, $"{row.Path} attempt {row.Attempt} ran {row.Node} before its parent committed");
                }
                parentOutput = Decode(committed.Output);
            }
            var route = Route(row.SlotId, slot, run, parentOutput);
            if (route is not { } expected || expected.Node != row.Node || Hex(expected.State) != row.InputState)
            {
                return new(InvariantId.SingleCommit, row.Path,
                    $"{row.Path} attempt {row.Attempt} ran {row.Node} on {row.InputState[..12]}, but its parent's committed output routes to "
                    + (route is { } r ? $"{r.Node} on {Hex(r.State)[..12]}" : "no node"));
            }
            if (DelayEnd(parentOutput) is { } end && row.At < end)
            {
                return new(InvariantId.SingleCommit, row.Path, $"{row.Path} attempt {row.Attempt} ran {row.Node} at {row.At:O}, before its delay ended at {end:O}");
            }
            var branches = expected.Fork is { } fork ? Branches(fork, run, record) : null;
            if (row.Branches != branches)
            {
                return new(InvariantId.SingleCommit, row.Path,
                    $"{row.Path} attempt {row.Attempt} joined [{row.Branches}], but its branches committed [{branches}]");
            }
        }
        return null;
    }

    /// <summary>
    /// The node and state a slot's parent's committed output routes it to, and, for a join, its fork. Null when
    /// the output does not carry the run on to this slot, or carries it on to a pass-through that runs no node.
    /// </summary>
    private static (string Node, StateAddress State, Guid? Fork)? Route(Guid slotId, AgentSlot slot, RunView run, SlotOutput? parentOutput)
    {
        if (slot.Parent is not { } parent)
        {
            return (run.StartNode, run.Seed.Input, null);
        }
        if (slot.Branch is { } name)
        {
            var (expectedId, forkOutput) = parentOutput is SlotOutput.Paused paused
                ? (LineageIds.Derive(parent, LineageIds.Next), paused.Resume)
                : (LineageIds.Branch(parent, name), parentOutput);
            return slotId == expectedId && forkOutput is SlotOutput.Forked forked
                   && forked.Branches.FirstOrDefault(b => b.Name == name) is { } branch
                ? (branch.Node, branch.State, null)
                : null;
        }
        if (slotId != LineageIds.Derive(parent, parentOutput is SlotOutput.Forked ? LineageIds.Join : LineageIds.Next))
        {
            return null;
        }
        return parentOutput switch
        {
            SlotOutput.Paused { Resume: null } => (run.StartNode, run.Seed.Input, null),
            SlotOutput.Paused paused => Continuation(paused.From, paused.Resume),
            _ => Continuation(parent, parentOutput),
        };
    }

    /// <summary>The end of the delay that <paramref name="output"/> released, held or not, or null when it released none.</summary>
    private static DateTimeOffset? DelayEnd(SlotOutput? output) => output switch
    {
        SlotOutput.Released released => released.Until,
        SlotOutput.Paused paused => DelayEnd(paused.Resume),
        _ => null,
    };

    private static (string Node, StateAddress State, Guid? Fork)? Continuation(Guid? from, SlotOutput? output) => output switch
    {
        SlotOutput.Continued continued => (continued.Next, continued.State, null),
        SlotOutput.Released released => (released.Then.Node, released.Then.State, null),
        SlotOutput.Suspended suspended => (suspended.Then.Node, suspended.Then.State, null),
        SlotOutput.Held held => (held.Then.Node, held.Then.State, null),
        SlotOutput.Forked forked => (forked.Then.Node, forked.Then.State, from),
        SlotOutput.RolledOver rolled => Continuation(rolled.From, rolled.Resume),
        _ => null,
    };

    /// <summary>
    /// How each branch of <paramref name="fork"/> ended, by the job state and committed output of its last slot, past
    /// every slot a control held it at, in the ledger's form.
    /// </summary>
    private static string Branches(Guid fork, RunView run, SimRecord record)
    {
        var forked = (SlotOutput.Forked)Decode(record.Committed(fork)!.Output)!;
        return string.Join(';', forked.Branches.OrderBy(b => b.Name, StringComparer.Ordinal).Select(b =>
        {
            var id = LineageIds.Branch(fork, b.Name);
            while (Decode(record.Committed(id)?.Output) is SlotOutput.Paused)
            {
                id = LineageIds.Derive(id, LineageIds.Next);
            }
            return (run.Slots[id].Job.State, Decode(record.Committed(id)?.Output)) switch
            {
                (JobState.Succeeded, SlotOutput.Completed completed) => $"{b.Name}=completed:{Hex(completed.State)}",
                (JobState.Succeeded, SlotOutput.Failed) or (JobState.DeadLettered or JobState.Quarantined, _) => $"{b.Name}=failed",
                _ => $"{b.Name}=skipped",
            };
        }));
    }

    /// <summary>
    /// ContinuationNotLost: a committed output that carries the run on has its successor in the run, and a fork
    /// has every branch and its join, unless a cancel marked the segment of the slot that committed it, which then
    /// refuses the append. A roll-over's successor is the root of the segment it rolled over into.
    /// </summary>
    private Finding? ContinuationNotLost(Snapshot snapshot, SimRecord record)
    {
        for (; _reportsChecked < record.Reports.Count; _reportsChecked++)
        {
            var report = record.Reports[_reportsChecked];
            if (report is not { Applied: true, Outcome: JobOutcome.Success } || Decode(report.Output) is not { } output || !AgentRuns.CarriesTheRunOn(output))
            {
                continue;
            }
            var run = snapshot.RunOf(report.JobId)!;
            IEnumerable<(string Label, Guid Id)> successors = output is SlotOutput.Forked forked
                ? [.. forked.Branches.Select(b => ("branch:" + b.Name, LineageIds.Branch(report.JobId, b.Name))), (LineageIds.Join, LineageIds.Derive(report.JobId, LineageIds.Join))]
                : [(LineageIds.Next, LineageIds.Derive(report.JobId, LineageIds.Next))];
            if (successors.FirstOrDefault(s => !run.Slots.ContainsKey(s.Id)) is { Label: { } missing }
                && !record.CancelledWorkflows.Contains(run.Slots[report.JobId].Job.WorkflowId!.Value))
            {
                return new(InvariantId.ContinuationNotLost, pathOf(report.JobId),
                    $"{pathOf(report.JobId)} attempt {report.Attempt} committed {output.GetType().Name} and the run has no {missing} slot after it");
            }
        }
        return null;
    }

    /// <summary>
    /// NoWorkAfterTerminalOrCancel: no node runs while a cancel of the run or of its attribute, or a disable,
    /// quarantine, or drain, that committed the snapshot age before is still open, and no node runs in an attempt
    /// claimed after the run's terminal output committed. A node start may read a lift at once, so a lifted cancel
    /// stops no node from its lift on. A cancel of the join
    /// a fork slot lists, committed or not, or of a slot that does the join's work after a control held it, stops every
    /// node after the fork as a cancel of the run does, unless an attempt of the join that committed ran before every
    /// node start read the cancel. A drain of an attribute stops only run starts. A control of an execution stops only
    /// the slots <see cref="StoppedBy"/> names. A fan-out branch is a node start like any other. An attempt whose process paused after its parent
    /// read may still run a node on the controls it read before the pause: that is the stated limit, from the
    /// control read to the node, not a violation.
    /// </summary>
    private Finding? NoWorkAfterTerminalOrCancel(Snapshot snapshot, SimRecord record)
    {
        foreach (var run in snapshot.Runs)
        {
            var cancels = record.Controls
                .Where(c => c.Run == run.Index && c is { Verb: ControlVerb.Cancel, Action: ControlAction.Applied, Execution: null })
                .Select(c => new HoldWindow(c.Verb, c.At, EndedAt(c.ControlId, record)))
                .ToList();
            var joinCancels = record.Controls
                .Where(c => c.Run == run.Index && c is { Verb: ControlVerb.Cancel, Action: ControlAction.Applied, Execution: not null }
                    && !record.Ledger.Any(r => r.RunId == run.RunId && r.Node == nameof(FanAgent.Join) && r.At < c.At + AgentControlSnapshot.MaxAge
                        && record.Reports.Any(p => p.JobId == r.SlotId && p.Attempt == r.Attempt && p is { Applied: true, Outcome: JobOutcome.Success })))
                .Select(c => (Window: new HoldWindow(c.Verb, c.At, EndedAt(c.ControlId, record)), Fork: ForkOfJoin(run, c.Execution!.Value)))
                .Where(c => c.Fork is not null)
                .Select(c => (c.Window, BeforeTheFork: UpTo(run, c.Fork!.Value)))
                .ToList();
            var holds = record.Controls
                .Where(c => c.Run == run.Index && c.Action == ControlAction.Applied && c switch
                {
                    { Verb: ControlVerb.Drain, Scope: SimControlScope.Attribute } => false,
                    { Verb: ControlVerb.Disable or ControlVerb.Quarantine or ControlVerb.Drain } => true,
                    { Verb: ControlVerb.Cancel, Execution: { } cancelled } => ForkOfJoin(run, cancelled) is null,
                    _ => false,
                })
                .Select(c => new HoldWindow(
                    c.Verb, c.At, EndedAt(c.ControlId, record), c.Execution, c.Execution is { } execution ? StoppedBy(run, execution, c.Verb) : null))
                .ToList();
            var terminal = record.Reports
                .Where(r => r is { Applied: true, Outcome: JobOutcome.Success } && run.Slots.TryGetValue(r.JobId, out var slot) && slot.Payload.Branch is null
                    && Decode(r.Output) is SlotOutput.Completed or SlotOutput.Failed or SlotOutput.Ended)
                .Select(r => (long?)r.Line).Min();
            foreach (var row in record.Ledger.Where(row => row.RunId == run.RunId))
            {
                if (!row.PausedAfterParentRead && cancels.Where(c => c.Holds(row.At)).Select(c => (DateTimeOffset?)c.Applied).Min() is { } cancelled)
                {
                    return new(InvariantId.NoWorkAfterTerminalOrCancel, row.Path,
                        $"{row.Path} attempt {row.Attempt} ran {row.Node} {(row.At - cancelled).TotalSeconds:0.###} s after r{run.Index}'s cancel committed");
                }
                if (!row.PausedAfterParentRead
                    && joinCancels.Where(c => c.Window.Holds(row.At) && !c.BeforeTheFork.Contains(row.SlotId)).Select(c => (DateTimeOffset?)c.Window.Applied).Min()
                        is { } joinCancelled)
                {
                    return new(InvariantId.NoWorkAfterTerminalOrCancel, row.Path,
                        $"{row.Path} attempt {row.Attempt} ran {row.Node} {(row.At - joinCancelled).TotalSeconds:0.###} s after the cancel of r{run.Index}'s join committed");
                }
                if (!row.PausedAfterParentRead && holds.FirstOrDefault(h => h.Holds(row.At) && h.Stops(row.SlotId)) is { } hold)
                {
                    var of = hold.Execution is { } execution ? $" of {pathOf(execution)}" : "";
                    return new(InvariantId.NoWorkAfterTerminalOrCancel, row.Path,
                        $"{row.Path} attempt {row.Attempt} ran {row.Node} {(row.At - hold.Applied).TotalSeconds:0.###} s into r{run.Index}'s {hold.Verb}{of}");
                }
                var claim = record.Claims.Last(c => c.JobId == row.SlotId && c.Attempt == row.Attempt);
                if (claim.Line > terminal)
                {
                    return new(InvariantId.NoWorkAfterTerminalOrCancel, row.Path,
                        $"{row.Path} attempt {row.Attempt}, claimed after r{run.Index}'s terminal output committed, ran {row.Node}");
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The fork whose join slot <paramref name="execution"/> stands for, or null: the join a fork slot lists, which the
    /// run shows before that slot commits, however the slot went on and whoever appended the join; or a slot that does
    /// the join's work after a control held it, by parents that each committed as paused.
    /// </summary>
    private static Guid? ForkOfJoin(RunView run, Guid execution)
    {
        if (run.Slots.Keys.Where(id => LineageIds.Derive(id, LineageIds.Join) == execution).Select(id => (Guid?)id).FirstOrDefault() is { } listedBy)
        {
            return listedBy;
        }
        var at = run.Slots.GetValueOrDefault(execution);
        while (at?.Payload is { Branch: null, Parent: { } parentId } && run.Slots.GetValueOrDefault(parentId) is { } parent)
        {
            if (parent.Output is SlotOutput.Forked)
            {
                return parentId;
            }
            at = parent.Output is SlotOutput.Paused ? parent : null;
        }
        return null;
    }

    /// <summary>Slot <paramref name="slotId"/> and every slot before it, by each slot's parent.</summary>
    private static HashSet<Guid> UpTo(RunView run, Guid slotId)
    {
        var slots = new HashSet<Guid>();
        Guid? at = slotId;
        while (at is { } id && slots.Add(id))
        {
            at = run.Slots.TryGetValue(id, out var slot) ? slot.Payload.Parent : null;
        }
        return slots;
    }

    /// <summary>
    /// WaitingNeedsNoWorker: once a hold commits, no worker takes its successor before the wait's deadline, or,
    /// with no deadline, before the loop's never, and while it is not taken it is not due before then, unless
    /// something woke it first: a signal posted since the hold, the end of the control that holds it, or a cancel or a
    /// drain that a node start could still read at the hold.
    /// </summary>
    private Finding? WaitingNeedsNoWorker(Snapshot snapshot, SimRecord record)
    {
        foreach (var run in snapshot.Runs)
        {
            foreach (var hold in run.Holds)
            {
                if (run.Slots.GetValueOrDefault(hold.DecidingSlotId)?.Job.State != JobState.Succeeded
                    || run.Slots.GetValueOrDefault(hold.SuccessorJobId)?.Job is not { } successor)
                {
                    continue;
                }
                var until = hold.Deadline ?? never;
                if (record.Claims.FirstOrDefault(c => c.JobId == successor.JobId) is { } claim)
                {
                    if (claim.At < until && !Woken(hold, run, record, claim.At))
                    {
                        return new(InvariantId.WaitingNeedsNoWorker, pathOf(successor.JobId),
                            $"{claim.Process} took {pathOf(successor.JobId)} at {claim.At:O}, but it waits on {hold.Reason} {hold.WaitKey} until {until:O} and nothing woke it");
                    }
                }
                else if (successor is { State: JobState.Scheduled or JobState.AwaitingParent } && successor.DueTime < until && snapshot.Now < until
                    && !Woken(hold, run, record, snapshot.Now))
                {
                    return new(InvariantId.WaitingNeedsNoWorker, pathOf(successor.JobId),
                        $"{pathOf(successor.JobId)} waits on {hold.Reason} {hold.WaitKey} until {until:O}, nothing woke it, and it is due at {successor.DueTime:O}");
                }
            }
        }
        return null;
    }

    /// <summary>
    /// A control of a run, applied at <paramref name="Applied"/> and ended at <paramref name="Ended"/>, or still open. A
    /// control of execution <paramref name="Execution"/> stops only the <paramref name="Slots"/>.
    /// </summary>
    private sealed record HoldWindow(ControlVerb Verb, DateTimeOffset Applied, DateTimeOffset? Ended, Guid? Execution = null, IReadOnlySet<Guid>? Slots = null)
    {
        /// <summary>True when every node start at <paramref name="at"/> reads the control: the snapshot age after it applied, and before it ended.</summary>
        public bool Holds(DateTimeOffset at) => at >= Applied + AgentControlSnapshot.MaxAge && (Ended is not { } ended || at < ended);

        public bool Stops(Guid slot) => Slots?.Contains(slot) ?? true;
    }

    /// <summary>
    /// The slots of <paramref name="run"/> whose node start a <paramref name="verb"/> of <paramref name="execution"/> stops.
    /// The execution's own slots are the execution and each slot that resumes it after a hold. The slots after it continue
    /// from one of those, or from a slot after it that only passed the run through or forked. A segment's root continues
    /// from the roll-over slot that created its segment, whether or not that slot committed. A drain lets the
    /// execution finish, so it stops only the slots after it; a disable or a quarantine stops both. The slot after a
    /// fan-out branch is the join it feeds, so a drain of a branch stops the join and each slot that resumes the join.
    /// A cancel stops both too, but not past a hold or a release of a delay, a signal wait, or a child wait that one of
    /// its own slots started.
    /// </summary>
    private static HashSet<Guid> StoppedBy(RunView run, Guid execution, ControlVerb verb)
    {
        var (own, after, inAWait) = (new HashSet<Guid> { execution }, new HashSet<Guid>(), new HashSet<Guid>());
        var branch = run.Slots.GetValueOrDefault(execution);
        while (branch?.Payload is { Branch: not null, Parent: { } parentId } && run.Slots.GetValueOrDefault(parentId) is { Output: SlotOutput.Paused } held)
        {
            branch = held;
        }
        if (verb == ControlVerb.Drain && branch?.Payload is { Branch: not null, Parent: { } fork })
        {
            after.Add(LineageIds.Derive(fork, LineageIds.Join));
        }
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (id, slot) in run.Slots)
            {
                if (slot.Payload.Parent is not { } parent || own.Contains(id) || after.Contains(id))
                {
                    continue;
                }
                var parentOutput = run.Slots.GetValueOrDefault(parent)?.Output;
                var waitEnds = verb == ControlVerb.Cancel && inAWait.Contains(parent) && parentOutput is SlotOutput.Held or SlotOutput.Released;
                var added = own.Contains(parent)
                    ? (parentOutput is SlotOutput.Paused ? own : after).Add(id)
                    : after.Contains(parent) && !waitEnds
                      && (AgentRuns.PassesThrough(parentOutput) || parentOutput is SlotOutput.Forked || slot.Payload.Continues is not null) && after.Add(id);
                if (added && (inAWait.Contains(parent) || own.Contains(parent) && parentOutput is SlotOutput.Suspended or SlotOutput.Delayed or SlotOutput.Spawning))
                {
                    inAWait.Add(id);
                }
                grew |= added;
            }
        }
        if (verb != ControlVerb.Drain)
        {
            after.UnionWith(own);
        }
        return after;
    }

    private static bool Woken(RunHold hold, RunView run, SimRecord record, DateTimeOffset by)
        => (hold.Reason == HoldReason.Wait
                ? record.Signals.Any(s => s.Run == run.Index && s.WaitKey == hold.WaitKey && s.Result is AgentSignalResult.Posted or AgentSignalResult.AlreadyPresent
                    && s.At >= hold.DecidedAt && s.At <= by)
                : record.Controls.Any(c => c.ControlId == hold.ControlId && c.Action == ControlAction.Ended && c.At <= by))
            || record.Controls.Any(c => c.Run == run.Index && c.Action == ControlAction.Applied && c.At <= by
                && c.Verb is ControlVerb.Cancel or ControlVerb.Drain && !EndedBefore(c.ControlId, hold.DecidedAt - AgentControlSnapshot.MaxAge, record));

    /// <summary>True when the control <paramref name="controlId"/> ended before <paramref name="at"/>.</summary>
    private static bool EndedBefore(Guid controlId, DateTimeOffset at, SimRecord record)
        => EndedAt(controlId, record) < at;

    /// <summary>When the control <paramref name="controlId"/> ended, or null while it is open.</summary>
    private static DateTimeOffset? EndedAt(Guid controlId, SimRecord record)
        => record.Controls.FirstOrDefault(c => c.ControlId == controlId && c.Action == ControlAction.Ended)?.At;

    /// <summary>
    /// SignalNotLost: a posted signal stays in the inbox of a segment of its run, consumed or pending. A consumed
    /// signal reaches the node of the attempt that committed its consuming slot, unless a control ended the run
    /// there, and no two committed slots consume it. A consuming slot may end cancelled only when a cancel marked its
    /// own segment, or an execution cancel of its run committed.
    /// </summary>
    private Finding? SignalNotLost(Snapshot snapshot, SimRecord record)
    {
        foreach (var run in snapshot.Runs)
        {
            if (record.Signals.FirstOrDefault(s => s.Run == run.Index && s.Result == AgentSignalResult.Posted
                    && !run.Signals.Any(inbox => inbox.DedupeKey == s.DedupeKey)) is { } lost)
            {
                return new(InvariantId.SignalNotLost, $"r{run.Index}:{lost.DedupeKey}", $"signal {lost.DedupeKey} was posted to r{run.Index} and is not in its inbox");
            }
            var executionCancelled = record.Controls.Any(c => c.Run == run.Index && c is { Verb: ControlVerb.Cancel, Action: ControlAction.Applied, Execution: not null });
            foreach (var signal in run.Signals)
            {
                if (signal.ConsumedBy is { } consumer && Undelivered(signal, consumer, run, record, executionCancelled) is { } why)
                {
                    return new(InvariantId.SignalNotLost, $"r{run.Index}:{signal.DedupeKey}", $"signal {signal.DedupeKey} of r{run.Index} was consumed by {why}");
                }
            }
            var consumedTwice = record.Ledger
                .Where(row => row.RunId == run.RunId && row.Signal is not null
                    && record.Reports.Any(r => r is { Applied: true, Outcome: JobOutcome.Success } && r.JobId == row.SlotId && r.Attempt == row.Attempt))
                .GroupBy(row => row.Signal!)
                .FirstOrDefault(g => g.Select(row => row.SlotId).Distinct().Count() > 1);
            if (consumedTwice is not null)
            {
                return new(InvariantId.SignalNotLost, $"r{run.Index}:{consumedTwice.Key}",
                    $"signal {consumedTwice.Key} of r{run.Index} is in the committed state of {string.Join(" and ", consumedTwice.Select(row => row.Path).Distinct())}");
            }
        }
        return null;
    }

    /// <summary>
    /// Why <paramref name="signal"/>, consumed by <paramref name="consumer"/>, never reached a node, or null
    /// while it may still, or did.
    /// </summary>
    private string? Undelivered(InboxSignal signal, Guid consumer, RunView run, SimRecord record, bool executionCancelled)
    {
        if (!run.Slots.TryGetValue(consumer, out var slot))
        {
            return $"{consumer:N}, which is no slot of the run";
        }
        var cancelled = executionCancelled || record.CancelledWorkflows.Contains(slot.Job.WorkflowId!.Value);
        var path = pathOf(consumer);
        switch (slot.Job.State)
        {
            case JobState.DeadLettered or JobState.Quarantined:
            case JobState.Cancelled when !cancelled:
                return $"{path}, which ended {slot.Job.State}";
            case JobState.Succeeded when record.Committed(consumer) is { } committed && Decode(committed.Output) is not SlotOutput.Ended:
                var token = JsonSerializer.Deserialize(signal.Payload.Span, SimJson.Default.Answer)!.Token;
                return record.Ledger.Any(row => row.SlotId == consumer && row.Attempt == committed.Attempt && row.Signal == token)
                    ? null
                    : $"{path}, whose committed attempt {committed.Attempt} did not take it";
            default:
                return null;
        }
    }

    /// <summary>
    /// NoOverwrite: a succeeded slot's output, and the state each output names, never change once seen, every
    /// named state resolves, and its content hashes to its address under the run's key. Each segment holds its own
    /// copy of a state, so each copy is checked in its segment.
    /// </summary>
    private Finding? NoOverwrite(Snapshot snapshot)
    {
        foreach (var run in snapshot.Runs)
        {
            foreach (var (slotId, output) in run.Outputs)
            {
                if (Changed(_outputs, slotId, output))
                {
                    return new(InvariantId.NoOverwrite, pathOf(slotId), $"the committed output of {pathOf(slotId)} changed");
                }
            }
            foreach (var ((segment, address), state) in run.States)
            {
                if (state is not { } content)
                {
                    return new(InvariantId.NoOverwrite, $"r{run.Index}", $"state {address[..12]} that an output of r{run.Index} names does not resolve in segment {segment:N}");
                }
                if (!_states.ContainsKey((segment, address)) && Hex(StateAddress.Of(run.Seed.RunKey, content.Span)) != address)
                {
                    return new(InvariantId.NoOverwrite, $"r{run.Index}", $"state {address[..12]} of r{run.Index} in segment {segment:N} holds content of another address");
                }
                if (Changed(_states, (segment, address), content))
                {
                    return new(InvariantId.NoOverwrite, $"r{run.Index}", $"state {address[..12]} of r{run.Index} in segment {segment:N} changed");
                }
            }
        }
        return null;
    }

    private static bool Changed<TKey>(Dictionary<TKey, byte[]> seen, TKey key, ReadOnlyMemory<byte> content)
        where TKey : notnull
    {
        if (seen.TryGetValue(key, out var first))
        {
            return !first.AsSpan().SequenceEqual(content.Span);
        }
        seen.Add(key, content.ToArray());
        return false;
    }

    public static SlotOutput? Decode(ReadOnlyMemory<byte>? bytes)
        => bytes is { Length: > 0 } output ? JsonSerializer.Deserialize(output.Span, AgentJson.Default.SlotOutput) : null;

    public static string Hex(StateAddress address) => Convert.ToHexString(address.Bytes.Span);
}
