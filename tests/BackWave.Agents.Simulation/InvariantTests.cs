using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Invariants;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation;

/// <summary>Planted cases a check must turn red, where the check before it stayed green.</summary>
public sealed class InvariantTests
{
    private static readonly AgentScenario OneNodeOneLoop = new(1, Nodes: 1, PoolSize: 1, TimeSpan.FromMinutes(4), [new RunStart(SimAgentKind.Loop, 3)]);

    /// <summary>
    /// The root slot is claimed before the cancel and pauses at its start, before it reads the controls, for
    /// 100 s. It resumes long past the cancel, reads controls that do not hold the cancel, and runs its node.
    /// The claim came before the cancel, so only the node's own time shows the break.
    /// </summary>
    [Fact]
    public async Task ANodeRunLongAfterACancel_IsRed_ThoughItsAttemptWasClaimedBeforeIt()
    {
        var plan = new AgentFaultPlan(OneNodeOneLoop,
        [
            new ControlFault(TimeSpan.FromSeconds(1), 0, ControlVerb.Cancel, null),
            new CrashFault("r0", 1, FaultPoint.SlotStart, CrashKind.Zombie, TimeSpan.FromSeconds(100)),
        ]);

        var sabotaged = await AgentSimulation.ReplayAsync(plan, Sabotage.CancelNotStored);
        var clean = await AgentSimulation.ReplayAsync(plan);

        Assert.Equal((InvariantId.NoWorkAfterTerminalOrCancel, "r0"), (sabotaged.Violation?.Invariant, sabotaged.Violation?.Subject));
        Assert.True(sabotaged.Record.Claims[0].At < sabotaged.Record.Controls[0].At);
        Assert.True(clean.Violation is null, clean.ToString());
    }

    /// <summary>
    /// The root slot reads the controls, then pauses for 100 s, and a cancel commits meanwhile. It resumes and
    /// runs its node on the controls it read: the stated limit, which is green. The same row from an attempt
    /// that did not pause after its read is red.
    /// </summary>
    [Fact]
    public async Task ANodeRunAfterAPauseThatFollowedItsControlRead_IsTheStatedLimit_AndTheSameRunWithoutThePauseIsRed()
    {
        var plan = new AgentFaultPlan(OneNodeOneLoop,
        [
            new ControlFault(TimeSpan.FromSeconds(1), 0, ControlVerb.Cancel, null),
            new CrashFault("r0", 1, FaultPoint.BeforeStateRead, CrashKind.Zombie, TimeSpan.FromSeconds(100)),
        ]);

        var result = await AgentSimulation.ReplayAsync(plan);
        var late = result.Record.Ledger.Single(row => row.Path == "r0");
        var unpaused = Copy(result.Record, row => row == late ? row with { PausedAfterParentRead = false } : row);

        Assert.True(result.Violation is null, result.ToString());
        Assert.True(late.PausedAfterParentRead);
        Assert.Equal(TimeSpan.FromSeconds(100), late.At - result.Record.Claims[0].At);
        Assert.Equal(InvariantId.NoWorkAfterTerminalOrCancel, Check(result.Final!, unpaused)?.Invariant);
    }

    /// <summary>
    /// A drain of r0 commits at 2 s and is lifted at 4 s, while the root slot pauses at its start until 20 s. The
    /// wait that r0 holds at 20 s is then woken a second later with no signal. The lifted drain ended long before any
    /// node start could read it at the hold, so it does not excuse the early wake.
    /// </summary>
    [Fact]
    public async Task AWaitWokenEarlyAfterADrainWasLifted_IsRed()
    {
        var plan = AgentFaultPlan.FromJson(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sabotage-WaitWakesEarly-after-a-lifted-drain.json")));

        var sabotaged = await AgentSimulation.ReplayAsync(plan, Sabotage.WaitWakesEarly);
        var clean = await AgentSimulation.ReplayAsync(plan);

        Assert.Equal(InvariantId.WaitingNeedsNoWorker, sabotaged.Violation?.Invariant);
        Assert.Contains(sabotaged.Record.Controls, c => c is { Verb: ControlVerb.Drain, Action: ControlAction.Ended });
        Assert.True(clean.Violation is null, clean.ToString());
    }

    /// <summary>
    /// A node run once a drain of its run had been open for the snapshot age is red. The same node is green when the
    /// drain committed less than the snapshot age before it, or ended before it ran.
    /// </summary>
    [Fact]
    public async Task ANodeRunAfterADrainWasOpenForTheSnapshotAge_IsRed()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var rows = result.Record.Ledger.Where(row => row.RunId == result.Final!.Runs[0].RunId && !row.PausedAfterParentRead).ToList();
        var late = rows.First(row => row.At == rows[^1].At);
        var drainId = Guid.NewGuid();
        SimRecord Drained(TimeSpan before, TimeSpan? endedBefore)
        {
            var record = Copy(result.Record, row => row);
            record.Controls.Add(new ControlFact(0, ControlVerb.Drain, drainId, ControlAction.Applied, late.At - before, 0));
            if (endedBefore is { } ended)
            {
                record.Controls.Add(new ControlFact(0, ControlVerb.Drain, drainId, ControlAction.Ended, late.At - ended, 0));
            }
            return record;
        }

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal(
            (InvariantId.NoWorkAfterTerminalOrCancel, late.Path),
            Check(result.Final!, Drained(AgentControlSnapshot.MaxAge, null)) is { } finding ? (finding.Invariant, finding.Subject) : default);
        Assert.Null(Check(result.Final!, Drained(AgentControlSnapshot.MaxAge - TimeSpan.FromMilliseconds(1), null)));
        Assert.Null(Check(result.Final!, Drained(AgentControlSnapshot.MaxAge, TimeSpan.FromMilliseconds(1))));
    }

    /// <summary>
    /// A node run once a cancel of its run had been open for the snapshot age is red, also when the cancel is lifted
    /// later. The same node is green when the lift committed before it ran, since a node start may read a lift at once.
    /// </summary>
    [Fact]
    public async Task ANodeRunAfterTheLiftOfACancel_IsGreen_AndTheSameRunBeforeTheLiftIsRed()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var rows = result.Record.Ledger.Where(row => row.RunId == result.Final!.Runs[0].RunId && !row.PausedAfterParentRead).ToList();
        var late = rows.First(row => row.At == rows[^1].At);
        var cancelId = Guid.NewGuid();
        SimRecord Cancelled(TimeSpan? liftedAfter)
        {
            var record = Copy(result.Record, row => row);
            record.Controls.Add(new ControlFact(0, ControlVerb.Cancel, cancelId, ControlAction.Applied, late.At - AgentControlSnapshot.MaxAge, 0));
            if (liftedAfter is { } after)
            {
                record.Controls.Add(new ControlFact(0, ControlVerb.Cancel, cancelId, ControlAction.Ended, late.At + after, 0));
            }
            return record;
        }

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal((InvariantId.NoWorkAfterTerminalOrCancel, late.Path), Check(result.Final!, Cancelled(null)) is { } open ? (open.Invariant, open.Subject) : default);
        Assert.Equal(
            (InvariantId.NoWorkAfterTerminalOrCancel, late.Path),
            Check(result.Final!, Cancelled(TimeSpan.FromMilliseconds(1))) is { } lifted ? (lifted.Invariant, lifted.Subject) : default);
        Assert.Null(Check(result.Final!, Cancelled(TimeSpan.Zero)));
    }

    [Fact]
    public async Task AListingThatDropsANodeSlot_IsRed()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var view = result.Final!.Runs[0];
        var run = result.Runs[0]!;
        List<AgentSlotView> listed =
        [
            .. view.Segments.SelectMany(segment => AgentSlots.List(
                segment, [.. view.Slots.Values.Where(s => s.Job.WorkflowId == segment).OrderBy(s => s.Job.Sequence)], view.Seed, view.StartNode)),
        ];
        var dropped = listed.First(slot => run.History.Any(e => e.ExecutionId == slot.ExecutionId));

        Assert.True(result.Violation is null, result.ToString());
        Assert.Null(SlotAgreement.Check(view, run, listed));
        Assert.Equal(InvariantId.SlotsAgreeWithRun, SlotAgreement.Check(view, run, [.. listed.Where(slot => slot != dropped)])?.Invariant);
    }

    /// <summary>A node run whose node is not the one its parent's committed output names is red, whatever the slot code decided.</summary>
    [Fact]
    public async Task ANodeRunOffTheRouteOfItsParentsCommittedOutput_IsRed()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var routed = result.Record.Ledger.First(row => row.Path == "r0/next");
        var misrouted = Copy(result.Record, row => row == routed ? row with { Node = routed.Node == "Act" ? "Think" : "Act" } : row);

        Assert.True(result.Violation is null, result.ToString());
        Assert.Null(Check(result.Final!, result.Record));
        Assert.Equal((InvariantId.SingleCommit, "r0/next"), Check(result.Final!, misrouted) is { } finding ? (finding.Invariant, finding.Subject) : default);
    }

    /// <summary>A state whose content does not hash to its address is red the first time it is seen, before any change could show.</summary>
    [Fact]
    public async Task AStateWhoseContentIsNotItsAddress_IsRedAtItsFirstSighting()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var run = result.Final!.Runs[0];
        var (address, content) = run.States.First();
        var states = run.States.ToDictionary(pair => pair.Key, pair => pair.Key == address ? (ReadOnlyMemory<byte>?)content!.Value.ToArray().Append((byte)'x').ToArray() : pair.Value);
        var overwritten = result.Final with { Runs = [run with { States = states }, .. result.Final.Runs.Skip(1)] };

        Assert.Null(Check(result.Final, result.Record));
        Assert.Equal((InvariantId.NoOverwrite, "r0"), Check(overwritten, result.Record) is { } finding ? (finding.Invariant, finding.Subject) : default);
    }

    /// <summary>A signal consumed by no slot of its run, or by a slot that dead-lettered, never reached a node.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignalConsumedByAMissingOrDeadLetteredSlot_IsRed(bool deadLettered)
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var run = result.Final!.Runs.First(r => r.Signals.Any(s => s.ConsumedBy is not null));
        var signal = run.Signals.First(s => s.ConsumedBy is not null);
        var planted = deadLettered
            ? run with
            {
                Slots = run.Slots.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Key == signal.ConsumedBy ? pair.Value with { Job = pair.Value.Job with { State = JobState.DeadLettered } } : pair.Value),
            }
            : run with { Signals = [.. run.Signals.Select(s => s == signal ? s with { ConsumedBy = Guid.Empty } : s)] };
        var snapshot = result.Final with { Runs = [.. result.Final.Runs.Select(r => r == run ? planted : r)] };

        Assert.Null(Check(result.Final, result.Record));
        Assert.Equal((InvariantId.SignalNotLost, $"r{run.Index}:{signal.DedupeKey}"), Check(snapshot, result.Record) is { } finding ? (finding.Invariant, finding.Subject) : default);
    }

    /// <summary>
    /// Seed 3962, without the loop graph run: an attribute cancel's sweep marks r3's first segment after r3 rolled over,
    /// and the cancel is lifted, so r3 goes on waiting in its second segment. A signal consumed there by a slot that then ended Cancelled never reached a node, and the mark
    /// on the segment r3 left does not excuse it: red. The same slot is green when a cancel marked its own segment.
    /// </summary>
    [Fact]
    public async Task ASignalLostInASegmentNoMarkReached_IsRed_ThoughALiftedCancelMarkedTheSegmentTheRunLeft()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.GenerateWithoutTheLoopGraph(3962));
        var run = result.Final!.Runs[3];
        var waiting = run.Slots.Values.Single(slot => slot.Job.WorkflowId == run.Segments[^1] && !slot.Job.State.IsTerminal());
        var taken = run.Signals.First(s => s.ConsumedBy is not null) with { DedupeKey = "r3-k1", ConsumedBy = waiting.Job.JobId };
        var lost = run with
        {
            Signals = [.. run.Signals, taken],
            Slots = run.Slots.ToDictionary(
                pair => pair.Key, pair => pair.Key == waiting.Job.JobId ? pair.Value with { Job = pair.Value.Job with { State = JobState.Cancelled } } : pair.Value),
        };
        var snapshot = result.Final with { Runs = [.. result.Final.Runs.Select(r => r == run ? lost : r)] };
        var markedThere = Copy(result.Record, row => row);
        markedThere.CancelledWorkflows.Add(run.Segments[^1]);

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal((AgentRunStatus.Waiting, 2), (result.Runs[3]!.Status, run.Segments.Count));
        Assert.Equal([run.Segments[0]], run.Segments.Where(result.Record.CancelledWorkflows.Contains));
        Assert.Contains(result.Record.Controls, c => c is { Run: 3, Verb: ControlVerb.Cancel, Action: ControlAction.Ended });
        Assert.Equal((InvariantId.SignalNotLost, "r3:r3-k1"), Check(snapshot, result.Record) is { } finding ? (finding.Invariant, finding.Subject) : default);
        Assert.Null(Check(snapshot, markedThere));
    }

    /// <summary>
    /// A run rolls over after its one node and waits in its second segment for a signal with no deadline, which is
    /// green. A cancel mark on that segment is red, also after the lift, and also with every slot ended, since the run
    /// still reads Waiting. A mark on the first segment alone is red while the cancel is open, and red when the run
    /// reads Cancelled while its second segment waits. It is green once the cancel is lifted and the run goes on: the
    /// run rolled over from that segment, so it refuses nothing the run still does.
    /// </summary>
    [Fact]
    public async Task ARolledOverRunWithACancelMark_IsGreenOnlyWhenTheMarkIsOnASegmentItLeft_TheCancelIsLifted_AndTheRunGoesOn()
    {
        var waits = new AgentScenario(1, Nodes: 1, PoolSize: 1, TimeSpan.FromMinutes(4), [new RunStart(SimAgentKind.CollectWithoutDeadline, 1)], NodesPerSegment: 1);
        var result = await AgentSimulation.ReplayAsync(new AgentFaultPlan(waits, []));
        var run = result.Runs[0]!;
        var view = result.Final!.Runs[0];
        var ended = result.Final with { Runs = [view with { Slots = view.Slots.ToDictionary(s => s.Key, s => s.Value with { Job = s.Value.Job with { State = JobState.Succeeded } }) }] };
        var cancelId = Guid.NewGuid();
        InvariantId? Marked(Guid segment, bool lifted, Snapshot? snapshot = null, AgentRunStatus? reads = null)
        {
            var record = Copy(result.Record, row => row);
            record.Controls.Add(new ControlFact(0, ControlVerb.Cancel, cancelId, ControlAction.Applied, result.Final.Now, 0));
            if (lifted)
            {
                record.Controls.Add(new ControlFact(0, ControlVerb.Cancel, cancelId, ControlAction.Ended, result.Final.Now, 0));
            }
            record.CancelledWorkflows.Add(segment);
            var finding = AgentSimulation.NewInvariants(id => id.ToString("N")).Quiescent(snapshot ?? result.Final, [run with { Status = reads ?? run.Status }], record);
            return finding is { Subject: "r0" } ? finding.Invariant : null;
        }

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal((AgentRunStatus.Waiting, 2), (run.Status, view.Segments.Count));
        Assert.Equal(InvariantId.MarkedRunKeepsNoLiveSlot, Marked(view.Segments[^1], lifted: true));
        Assert.Equal(InvariantId.MarkedRunKeepsNoLiveSlot, Marked(view.Segments[^1], lifted: true, ended));
        Assert.Equal(InvariantId.MarkedRunKeepsNoLiveSlot, Marked(run.RunId, lifted: false));
        Assert.Equal(InvariantId.MarkedRunKeepsNoLiveSlot, Marked(run.RunId, lifted: true, reads: AgentRunStatus.Cancelled));
        Assert.Null(Marked(run.RunId, lifted: true));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task ARunReadWithACountOffItsHistory_IsRed(int off)
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(1));
        var runs = result.Runs.ToList();
        var run = runs[0]!;
        runs[0] = run with { Totals = run.Totals with { NodeExecutions = run.History.Count + off } };

        Assert.True(result.Violation is null, result.ToString());
        Assert.Null(Quiescent(result.Final!, result.Runs, result.Record));
        Assert.Equal((InvariantId.NodeCountMatchesHistory, "r0"), Quiescent(result.Final!, runs, result.Record) is { } finding ? (finding.Invariant, finding.Subject) : default);
    }

    private static Finding? Quiescent(Snapshot snapshot, IReadOnlyList<AgentRun?> runs, SimRecord record)
        => AgentSimulation.NewInvariants(id => id.ToString("N")).Quiescent(snapshot, runs, record);

    private static Finding? Check(Snapshot snapshot, SimRecord record) => AgentSimulation.NewInvariants(id => id.ToString("N")).After(snapshot, record);

    private static SimRecord Copy(SimRecord record, Func<LedgerRow, LedgerRow> ledger)
    {
        var copy = new SimRecord();
        copy.Claims.AddRange(record.Claims);
        copy.Reports.AddRange(record.Reports);
        copy.Ledger.AddRange(record.Ledger.Select(ledger));
        copy.Signals.AddRange(record.Signals);
        copy.Controls.AddRange(record.Controls);
        copy.CancelledWorkflows.UnionWith(record.CancelledWorkflows);
        copy.ContinuedAfterTheirMark.AddRange(record.ContinuedAfterTheirMark);
        return copy;
    }
}
