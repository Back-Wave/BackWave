using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation;

/// <summary>Minimized plans of Agents bugs the harness found with no sabotage. Each stays green once its fix lands.</summary>
public sealed class RegressionTests
{
    /// <summary>
    /// Attempt 1 of r0's first slot appends r0/next, due now, and dies before its outcome write. A disable lands.
    /// Attempt 2 holds the run with the same successor id. No worker takes r0/next until the disable is lifted.
    /// </summary>
    [Fact]
    public async Task AHoldAfterAnEarlierAttemptAppended_KeepsItsSuccessorUntilTheDisableIsLifted()
    {
        var result = await ReplayGreenAsync("regression-hold-keeps-an-earlier-attempts-successor-held");

        var trace = result.Trace!.ToList();
        var lifted = trace.FindIndex(line => line.EndsWith("operator ended Disable r0 = Lifted", StringComparison.Ordinal));
        var successorStarts = trace.FindIndex(line => line.Contains("r0/next attempt 1 on", StringComparison.Ordinal));
        Assert.InRange(lifted, 0, successorStarts);
        Assert.Equal(AgentRunStatus.Completed, result.Runs[0]!.Status);
    }

    /// <summary>
    /// A control committed at t holds at every node start from t + 5 s, so a waiting slot that reads a disable
    /// or a quarantine runs no node on a decision that it or an earlier attempt took before the hold.
    /// <list type="bullet">
    /// <item><c>retry-runs-its-claimed-signal</c>: attempt 1 of r3/next/next claims r3-k1 and dies after its
    /// append; a disable commits at 19.9 s; attempt 2 must not run Collect with r3-k1.</item>
    /// <item><c>zombie-runs-the-claim-of-its-retry</c>: attempt 1 of r2/next pauses after its parent read;
    /// attempt 2 claims r2-k0 and commits; a disable commits at 72.4 s; attempt 1 resumes at 85.2 s and must
    /// not run Collect with attempt 2's claim.</item>
    /// <item><c>retry-runs-its-timeout</c>: an earlier attempt of r2/next/next/next/next times out; a
    /// quarantine commits; attempt 3 must not run Collect on the timeout inside the quarantine.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-hold-retry-runs-its-claimed-signal")]
    [InlineData("regression-hold-zombie-runs-the-claim-of-its-retry")]
    [InlineData("regression-hold-retry-runs-its-timeout")]
    public async Task AWaitingSlotThatReadsAHoldingControl_RunsNoNodeOnAnEarlierDecision(string fixture)
        => await ReplayGreenAsync(fixture);

    /// <summary>
    /// A node pauses inside r0/next attempt 1 past its lease, resumes, and claims attempt 2 of the same job
    /// while attempt 1 still runs. When a heartbeat then reports the lease lost, the deterministic pump abandons
    /// the lost execution and keeps the new one, as the hosted Worker Group does.
    /// </summary>
    [Fact]
    public async Task ADeterministicPumpThatReclaimsAJobItStillRuns_AbandonsTheLostExecutionWithoutThrowing()
        => await ReplayGreenAsync("regression-pump-reclaims-a-job-it-still-runs");

    /// <summary>
    /// r0 joins at 2 s and delays until 32 s. A disable and a drain of r0 commit at 5 s and 5.5 s, in either order.
    /// The drain's sweep wakes the delay, and the woken slot holds on the disable. When the drain ends first, the
    /// disable's lift resumes the run at 25 s or 25.5 s, and Report must still wait until 32 s. When the disable
    /// ends first, the resumed slot reads the drain and ends the run drained.
    /// </summary>
    [Theory]
    [InlineData("regression-delay-disable-then-drain-drain-ends-first", AgentRunStatus.Completed)]
    [InlineData("regression-delay-drain-then-disable-drain-ends-first", AgentRunStatus.Completed)]
    [InlineData("regression-delay-disable-then-drain-disable-ends-first", AgentRunStatus.Drained)]
    [InlineData("regression-delay-drain-then-disable-disable-ends-first", AgentRunStatus.Drained)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_RunsNoNodeBeforeItsEnd(string fixture, AgentRunStatus status)
        => Assert.Equal(status, (await ReplayGreenAsync(fixture)).Runs[0]!.Status);

    /// <summary>
    /// r0 joins at 2 s and delays until 32 s. A drain of r0 commits at 5 s, and its sweep wakes the delay at 10 s.
    /// The node that takes the woken slot pauses at the slot's start until 20 s, and the drain ends at 12 s, so the
    /// slot reads no control. It must wait out the delay, not run Report at 20 s.
    /// </summary>
    [Fact]
    public async Task ADelayWhoseDrainEndsBeforeTheWokenSlotReadsIt_RunsNoNodeBeforeItsEnd()
        => Assert.Equal(AgentRunStatus.Completed, (await ReplayGreenAsync("regression-delay-drain-lifted-before-the-woken-slot-reads-it")).Runs[0]!.Status);

    /// <summary>
    /// Node n0g4 claims r3/next/next/next/next and a control sweep in one claim. The slot kills the node at its
    /// parent read. The dead node must start no handler of that claim, so the slot's lease expires, another node
    /// retries it, and the run settles.
    /// </summary>
    [Fact]
    public async Task ANodeKilledByTheFirstJobOfAClaim_StartsNoOtherJobOfIt()
        => Assert.Equal(AgentRunStatus.Completed, (await ReplayGreenAsync("regression-a-killed-node-starts-no-handler-of-its-claim")).Runs[3]!.Status);

    /// <summary>
    /// The fork slot of r1 appends its branch and its join, and its node is killed before the outcome write. An
    /// execution cancel of the branch cancels it while it waits for the fork. The join must wait for the fork's retry
    /// to commit, then run, so r1 ends instead of staying Running with nothing left to run.
    /// </summary>
    [Fact]
    public async Task AJoinWhoseBranchesAreCancelledBeforeTheForkCommits_RunsAfterTheForkRetry()
        => Assert.Equal(AgentRunStatus.Completed, (await ReplayGreenAsync("regression-a-join-waits-for-its-fork-after-every-branch-is-cancelled")).Runs[1]!.Status);

    /// <summary>
    /// A drain sweep pauses after it reads a page, past the drain's end. Meanwhile a quarantine holds a slot of r2
    /// (<c>quarantine-hold</c>), or a slot waits for a signal (<c>signal-wait</c>). When the sweep goes on, it must
    /// wake neither: the drain it serves has ended, so no worker takes the held slot before its wait ends.
    /// </summary>
    [Theory]
    [InlineData("regression-a-sweep-paused-across-the-drain-lift-wakes-no-quarantine-hold")]
    [InlineData("regression-a-sweep-paused-across-the-drain-lift-wakes-no-signal-wait")]
    public async Task ADrainSweepThatPausesAcrossTheLift_WakesNoHoldThatCameAfter(string fixture)
        => await ReplayGreenAsync(fixture);

    /// <summary>
    /// An Execution Cancel of r1's pending join also ends the branches it joins, so no node of r1 runs after it.
    /// <list type="bullet">
    /// <item><c>a-branch-retry-runs-no-node</c>: branch b dies in its call; the cancel commits at 25.2 s; its retry
    /// must not run Search.</item>
    /// <item><c>before-the-fork-commits</c>: the fork dies after its parent read, so the run lists its join before the
    /// join exists; the cancel commits at 18.4 s; the fork's retry appends that join, and no branch may run.</item>
    /// <item><c>while-a-disable-holds-the-fork</c>: a run disable holds each branch and the join that the fork appends at
    /// 15 s; the cancel of the join the run lists commits at 30 s; after the lift at 62 s no branch may run.</item>
    /// <item><c>past-a-join-paused-on-a-held-branch</c>: a disable of branch a holds it from its start; the join pauses on
    /// it at 9.9 s, and the cancel names the slot that joins after it at 25.6 s; after the lift at 62 s branch a must not run.</item>
    /// <item><c>listed-before-a-quarantine-reaches-the-fork</c>: the fork dies at its start, so the run lists its join
    /// before the join exists; a quarantine of r1's team commits at 23.2 s and the cancel at 25.8 s; the fork's retry
    /// meets the quarantine at 33 s and appends that join, and no node of r1 may run after it.</item>
    /// <item><c>appended-by-a-dead-fork-attempt</c>: the fork appends its branches and join and dies, so the join the run
    /// lists exists before the fork commits; a quarantine of r1's team commits at 23.2 s and the cancel at 25.8 s; the
    /// fork's retry meets the quarantine at 33 s, and no node of r1 may run after it.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-join-cancel-a-branch-retry-runs-no-node")]
    [InlineData("regression-join-cancel-before-the-fork-commits")]
    [InlineData("regression-join-cancel-while-a-disable-holds-the-fork")]
    [InlineData("regression-join-cancel-past-a-join-paused-on-a-held-branch")]
    [InlineData("regression-join-cancel-listed-before-a-quarantine-reaches-the-fork")]
    [InlineData("regression-join-cancel-appended-by-a-dead-fork-attempt")]
    public async Task AnExecutionCancelOfAPendingJoin_RunsNoNodeOfTheRunAfterIt_AndEndsItCancelled(string fixture)
        => Assert.Equal(AgentRunStatus.Cancelled, (await ReplayGreenAsync(fixture)).Runs[1]!.Status);

    /// <summary>
    /// A cancel's sweep marks the segment of r3, which waits for a signal with no deadline, and stops before it cancels
    /// the segment's slots. The cancel is lifted before the sweep's retry, which reads the lift. The marked segment
    /// refuses every signal and append, so the retry must still cancel the waiting slot: r3 ends Cancelled and keeps no
    /// live slot.
    /// <list type="bullet">
    /// <item><c>killed-after-its-mark</c>: a cancel of r3 commits at 30.2 s, and its sweep is killed after the mark; the
    /// lift commits at 55.7 s, and the lease expiry starts attempt 2 at 62.2 s.</item>
    /// <item><c>failed-after-its-mark</c>: a cancel of team odd commits at 129.4 s; attempt 1 of its sweep pauses at its
    /// start past its lease; attempt 2 marks r3 at 161.4 s and fails; the lift commits at 164 s, and the retry policy
    /// starts attempt 3 at 165.4 s. The sweep never reaches r1, which goes on.</item>
    /// <item><c>killed-after-a-later-segment-mark</c>: each node rolls its run over, so r3 waits in its second segment; a
    /// cancel of r3 commits at 30.2 s, and its sweep marks both segments and is killed after the second mark; the lift
    /// commits at 55.7 s, and attempt 2 at 62.2 s must cancel the waiting slot of the second segment.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-a-cancel-lifted-before-the-retry-of-a-sweep-killed-after-its-mark")]
    [InlineData("regression-a-cancel-lifted-before-the-retry-of-a-sweep-failed-after-its-mark")]
    [InlineData("regression-a-cancel-lifted-before-the-retry-of-a-sweep-killed-after-a-later-segment-mark")]
    public async Task ACancelSweepThatStopsAfterAMark_AndRetriesAfterTheLift_EndsTheMarkedRunCancelled(string fixture)
        => Assert.Equal(AgentRunStatus.Cancelled, (await ReplayGreenAsync(fixture)).Runs[3]!.Status);

    /// <summary>
    /// An Execution Drain of r1's branch a, which the run lists before the fork commits, ends r1 drained at the join it
    /// feeds, so no Join node runs once the drain is visible.
    /// <list type="bullet">
    /// <item><c>listed-before-the-fork-commits</c>: the drain commits at 0.65 s, before branch a exists; branch a runs
    /// Search at 5.65 s, and the join at 10 s must end the run.</item>
    /// <item><c>a-zombie-branch-attempt-runs-again</c>: the drain commits at 0.56 s; attempt 1 of branch a pauses in its
    /// call, and attempt 2 runs Search at 33 s; the join at 34 s must end the run.</item>
    /// <item><c>past-a-quarantined-branch</c>: the drain commits at 0.66 s and a quarantine of branch a at 0.93 s; the join
    /// pauses on the held branch at 35.3 s; after the release at 45.7 s, the slot that resumes branch a ends only that branch, and
    /// the slot that joins after the pause must end the run.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-branch-drain-listed-before-the-fork-commits")]
    [InlineData("regression-branch-drain-a-zombie-branch-attempt-runs-again")]
    [InlineData("regression-branch-drain-past-a-quarantined-branch")]
    [InlineData("regression-branch-drain-outlives-a-cleanup-before-the-fork-commits")]
    public async Task AnExecutionDrainOfABranch_RunsNoJoinNode_AndEndsTheRunDrained(string fixture)
        => Assert.Equal(AgentRunStatus.Drained, (await ReplayGreenAsync(fixture)).Runs[1]!.Status);

    [Fact]
    public async Task AnExecutionDisableOfABranch_ListedBeforeTheForkCommits_OutlivesACleanup_AndHoldsTheBranchUntilItsLift()
        => Assert.Equal(AgentRunStatus.Completed, (await ReplayGreenAsync("regression-branch-disable-outlives-a-cleanup-before-the-fork-commits")).Runs[1]!.Status);

    /// <summary>
    /// A roll-over slot creates the next segment and dies before its outcome write, so the segment's root runs while
    /// the roll-over has no output. A read of the run goes on past that slot to the segment's root, so it reads the state
    /// the current segment holds after the run rolls over again, and a cancel that ends the roll-over slot does not end
    /// the run while its next segment goes on.
    /// <list type="bullet">
    /// <item><c>uncommitted-roll-over</c>: each node rolls its run over; r3/next is killed after it creates the next segment;
    /// a signal at 17.5 s rolls r3 over again, and a cancel of r3 at 24.4 s cancels r3/next before its retry; no later
    /// read of r3 may throw.</item>
    /// <item><c>by-a-control-apply</c>: r2/next creates the next segment, and the kill of r3/next before its outcome write
    /// takes the outcomes of both down; a signal at 7 s rolls r2 over again, and the run read that applies an Execution
    /// Cancel of r2 at 7.3 s may not throw.</item>
    /// <item><c>reads-cancelled</c>: r3/next creates the next segment and is killed; a cancel of r3 at 24.4 s marks the
    /// first segment, and its sweep pauses; the cancel is lifted at 26.4 s, and the resumed sweep cancels r3/next and
    /// marks nothing more, so r3 goes on waiting in its next segment and may not read Cancelled.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-run-read-past-an-uncommitted-roll-over")]
    [InlineData("regression-run-read-past-an-uncommitted-roll-over-by-a-control-apply")]
    [InlineData("regression-run-read-past-an-uncommitted-roll-over-reads-cancelled")]
    public async Task ARunRead_PastARollOverSlotThatHasNotCommitted_ReadsTheCurrentState(string fixture)
        => await ReplayGreenAsync(fixture);

    /// <summary>
    /// An Execution control covers the slots that go on from its execution's output, in a later segment too, also
    /// when the segment's root starts before the roll-over slot that created its segment commits.
    /// <list type="bullet">
    /// <item><c>killed</c>: each node rolls its run over; a Disable of execution r0 commits at 11 s while r0 waits 19.5 s on
    /// its call; r0/next creates the next segment and is killed before its outcome write, and r0/next/next may not run
    /// Think at 19.5 s inside the Disable.</item>
    /// <item><c>race</c>: a Quarantine of execution r0/next/next/next commits at 151.4 s; with no crash on r0, another node
    /// claims the next segment's root before the roll-over's outcome write, and may not run Think at 160 s inside it.</item>
    /// <item><c>cancel</c>: the <c>killed</c> plan with an Execution Cancel of r0 in place of the Disable; r0/next/next may not
    /// run Think inside it.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-execution-control-past-an-uncommitted-roll-over-killed")]
    [InlineData("regression-execution-control-past-an-uncommitted-roll-over-race")]
    [InlineData("regression-execution-control-past-an-uncommitted-roll-over-cancel")]
    public async Task AnExecutionControlOfTheNodeBeforeARollOver_HoldsTheSegmentsRoot_BeforeTheRollOverCommits(string fixture)
        => await ReplayGreenAsync(fixture);

    /// <summary>
    /// Every second node rolls the run over. Attempt 1 of r2/next takes r2-k0, posted at 9.1 s, runs Collect,
    /// appends the roll-over slot under its successor's id, and is killed. A quarantine of r2 commits at 87.9 s, and
    /// attempt 2 holds on it, which hands the claim of r2-k0 to that slot. After the release the slot does the wait's
    /// work in place and takes r2-k0, so Collect gets it.
    /// </summary>
    [Fact]
    public async Task AHeldWaitWhoseSuccessorIsARollOverSlot_DeliversItsClaimedSignal()
        => await ReplayGreenAsync("regression-held-wait-hands-its-signal-to-a-roll-over");

    /// <summary>
    /// Seed 1446: the root slot of r1 runs Plan and pauses after its state put, from 1 s to 6.3 s. A cancel of r1
    /// commits at 2.3 s, so the append of Plan's successor finds the run cancelled. The run reads Cancelled, and its
    /// history lists Plan, which its node execution count includes.
    /// </summary>
    [Fact]
    public async Task ANodeWhoseAppendFindsTheRunCancelled_IsInTheHistoryItsCountIncludes()
    {
        var result = await ReplayGreenAsync("regression-a-node-cancelled-at-its-append-is-in-the-history");

        var run = result.Runs[1]!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal((1, "Plan"), (run.Totals.NodeExecutions, Assert.Single(run.History).Node));
    }

    private static async Task<SimResult> ReplayGreenAsync(string fixture)
    {
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".json")));

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.True(result.Violation is null, result.ToString());
        return result;
    }
}
