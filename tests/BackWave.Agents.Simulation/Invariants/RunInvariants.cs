using System.Text.Json;
using BackWave.Agents.Simulation.Harness;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

internal sealed record Finding(InvariantId Invariant, string Detail);

/// <summary>
/// The run invariants, as checks of one snapshot against the record of what the processes saw. They run after
/// every step, in the order of <see cref="InvariantId"/>, and the first finding stops the simulation.
/// <see cref="Quiescent"/> adds the one check that holds only once nothing is left to run.
/// </summary>
internal sealed class RunInvariants(DateTimeOffset never, Func<Guid, string> pathOf)
{
    private readonly Dictionary<Guid, byte[]> _outputs = [];
    private readonly Dictionary<string, byte[]> _states = [];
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
    /// NoSilentStuck: once nothing is left to run, every run has ended, or waits for a signal with no deadline
    /// and no unconsumed signal on its key. A run still running, or waiting for anything else, is stuck.
    /// </summary>
    public static Finding? Quiescent(Snapshot snapshot, IReadOnlyList<AgentRun?> runs)
    {
        foreach (var view in snapshot.Runs)
        {
            var run = runs[view.Index];
            var settled = run?.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained
                || (run is { Status: AgentRunStatus.Waiting, Wait: { Reason: AgentWaitReason.Signal, Until: null, WaitKey: var key } }
                    && !view.Signals.Any(s => s.ConsumedBy is null && s.WaitKey == key && (s.ExpiresAt is null || s.ExpiresAt > snapshot.Now)));
            if (!settled)
            {
                return new(InvariantId.NoSilentStuck, $"r{view.Index} is {run?.Status.ToString() ?? "gone"} {run?.Wait} with nothing left to run");
            }
        }
        return null;
    }

    /// <summary>
    /// SingleCommit: a slot commits at most one success, and every node run, of any attempt, runs the node and
    /// state that its parent's committed output routes it to.
    /// </summary>
    private Finding? SingleCommit(Snapshot snapshot, SimRecord record)
    {
        if (record.Reports.Where(r => r is { Applied: true, Outcome: JobOutcome.Success }).GroupBy(r => r.JobId).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            return new(InvariantId.SingleCommit, $"{pathOf(twice.Key)} committed {twice.Count()} successes");
        }
        for (; _ledgerChecked < record.Ledger.Count; _ledgerChecked++)
        {
            var row = record.Ledger[_ledgerChecked];
            var run = snapshot.RunOf(row.SlotId)!;
            var slot = run.Slots[row.SlotId].Payload;
            SlotOutput? parentOutput = null;
            if (slot.Parent is { } parent)
            {
                if (record.Committed(parent) is not { } committed || committed.Line > row.Line)
                {
                    return new(InvariantId.SingleCommit, $"{row.Path} attempt {row.Attempt} ran {row.Node} before its parent committed");
                }
                parentOutput = Decode(committed.Output);
            }
            (string Node, StateAddress State)? route = AgentRuns.Resolve(row.SlotId, slot, run.Seed, run.StartNode, parentOutput) switch
            {
                SlotWork.RunNode node => (node.Node, node.State),
                SlotWork.RunBranch branch => (branch.Node, branch.State),
                SlotWork.Wait wait => (wait.Then.Node, wait.Then.State),
                _ => null,
            };
            if (route is not { } expected || expected.Node != row.Node || Hex(expected.State) != row.InputState)
            {
                return new(InvariantId.SingleCommit,
                    $"{row.Path} attempt {row.Attempt} ran {row.Node} on {row.InputState[..12]}, but its parent's committed output routes to "
                    + (route is { } r ? $"{r.Node} on {Hex(r.State)[..12]}" : "no node"));
            }
        }
        return null;
    }

    /// <summary>ContinuationNotLost: a committed output that carries the run on has its successor in the run, unless the run was cancelled.</summary>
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
            var successor = LineageIds.Derive(report.JobId, output is SlotOutput.Forked ? LineageIds.Join : LineageIds.Next);
            if (!run.Slots.ContainsKey(successor) && !record.CancelledWorkflows.Contains(run.RunId))
            {
                return new(InvariantId.ContinuationNotLost,
                    $"{pathOf(report.JobId)} attempt {report.Attempt} committed {output.GetType().Name} and the run has no slot after it");
            }
        }
        return null;
    }

    /// <summary>
    /// NoWorkAfterTerminalOrCancel: no node runs in an attempt claimed once the snapshot age has passed since a
    /// cancel committed, or claimed after the run's terminal output committed. A lease-lost zombie that was
    /// claimed earlier may still run a node: that is the stated limit, not a violation.
    /// </summary>
    private static Finding? NoWorkAfterTerminalOrCancel(Snapshot snapshot, SimRecord record)
    {
        foreach (var run in snapshot.Runs)
        {
            var cancelled = record.Controls
                .Where(c => c.Run == run.Index && c is { Verb: ControlVerb.Cancel, Action: ControlAction.Applied })
                .Select(c => (DateTimeOffset?)c.At).Min();
            var terminal = record.Reports
                .Where(r => r is { Applied: true, Outcome: JobOutcome.Success } && run.Slots.TryGetValue(r.JobId, out var slot) && slot.Payload.Branch is null
                    && Decode(r.Output) is SlotOutput.Completed or SlotOutput.Failed or SlotOutput.Ended)
                .Select(r => (long?)r.Line).Min();
            foreach (var row in record.Ledger.Where(row => row.RunId == run.RunId))
            {
                var claim = record.Claims.Last(c => c.JobId == row.SlotId && c.Attempt == row.Attempt);
                if (claim.At >= cancelled + AgentControlSnapshot.MaxAge)
                {
                    return new(InvariantId.NoWorkAfterTerminalOrCancel,
                        $"{row.Path} attempt {row.Attempt}, claimed {(claim.At - cancelled!.Value).TotalSeconds:0.###} s after r{run.Index}'s cancel committed, ran {row.Node}");
                }
                if (claim.Line > terminal)
                {
                    return new(InvariantId.NoWorkAfterTerminalOrCancel,
                        $"{row.Path} attempt {row.Attempt}, claimed after r{run.Index}'s terminal output committed, ran {row.Node}");
                }
            }
        }
        return null;
    }

    /// <summary>
    /// WaitingNeedsNoWorker: once a hold commits, no worker takes its successor before the wait's deadline, or,
    /// with no deadline, before the loop's never, and while it is not taken it is not due before then, unless
    /// something woke it first: a signal posted since the hold, the end of the control that holds it, or a cancel.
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
                        return new(InvariantId.WaitingNeedsNoWorker,
                            $"{claim.Process} took {pathOf(successor.JobId)} at {claim.At:O}, but it waits on {hold.Reason} {hold.WaitKey} until {until:O} and nothing woke it");
                    }
                }
                else if (successor is { State: JobState.Scheduled or JobState.AwaitingParent } && successor.DueTime < until && snapshot.Now < until
                    && !Woken(hold, run, record, snapshot.Now))
                {
                    return new(InvariantId.WaitingNeedsNoWorker,
                        $"{pathOf(successor.JobId)} waits on {hold.Reason} {hold.WaitKey} until {until:O}, nothing woke it, and it is due at {successor.DueTime:O}");
                }
            }
        }
        return null;
    }

    private static bool Woken(RunHold hold, RunView run, SimRecord record, DateTimeOffset by)
        => (hold.Reason == HoldReason.Wait
                ? record.Signals.Any(s => s.Run == run.Index && s.Result is AgentSignalResult.Posted or AgentSignalResult.AlreadyPresent
                    && s.At >= hold.DecidedAt && s.At <= by)
                : record.Controls.Any(c => c.ControlId == hold.ControlId && c.Action == ControlAction.Ended && c.At <= by))
            || record.Controls.Any(c => c.Run == run.Index && c.Verb == ControlVerb.Cancel && c.At <= by);

    /// <summary>SignalNotLost: a posted signal stays in its run's inbox, consumed or pending, and no two committed slots consume it.</summary>
    private static Finding? SignalNotLost(Snapshot snapshot, SimRecord record)
    {
        foreach (var run in snapshot.Runs)
        {
            if (record.Signals.FirstOrDefault(s => s.Run == run.Index && s.Result == AgentSignalResult.Posted
                    && !run.Signals.Any(inbox => inbox.DedupeKey == s.DedupeKey)) is { } lost)
            {
                return new(InvariantId.SignalNotLost, $"signal {lost.DedupeKey} was posted to r{run.Index} and is not in its inbox");
            }
            var consumedTwice = record.Ledger
                .Where(row => row.RunId == run.RunId && row.Signal is not null
                    && record.Reports.Any(r => r is { Applied: true, Outcome: JobOutcome.Success } && r.JobId == row.SlotId && r.Attempt == row.Attempt))
                .GroupBy(row => row.Signal!)
                .FirstOrDefault(g => g.Select(row => row.SlotId).Distinct().Count() > 1);
            if (consumedTwice is not null)
            {
                return new(InvariantId.SignalNotLost,
                    $"signal {consumedTwice.Key} of r{run.Index} is in the committed state of {string.Join(" and ", consumedTwice.Select(row => row.Path).Distinct())}");
            }
        }
        return null;
    }

    /// <summary>NoOverwrite: a succeeded slot's output, and the state each output names, never change once seen, and every named state resolves.</summary>
    private Finding? NoOverwrite(Snapshot snapshot)
    {
        foreach (var run in snapshot.Runs)
        {
            foreach (var (slotId, output) in run.Outputs)
            {
                if (Changed(_outputs, slotId, output))
                {
                    return new(InvariantId.NoOverwrite, $"the committed output of {pathOf(slotId)} changed");
                }
            }
            foreach (var (address, state) in run.States)
            {
                if (state is not { } content)
                {
                    return new(InvariantId.NoOverwrite, $"state {address[..12]} that an output of r{run.Index} names does not resolve");
                }
                if (Changed(_states, address, content))
                {
                    return new(InvariantId.NoOverwrite, $"state {address[..12]} of r{run.Index} changed");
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
