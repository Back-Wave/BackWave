using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentRollOverTests
{
    private static readonly TimeSpan LeaseLapse = SqliteAgentHost.Lease * 2;

    [Fact]
    public async Task ARunThatRollsOverAgain_PastARollOverSlotKilledAfterItsContinue_ReadsItsCurrentState()
    {
        await using var host = SqliteAgentHost.Start(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<SqliteCounterAgent, CountState>(new CountState(1, 4));
        await host.RunOneAsync();
        await host.RunOneWithoutOutcomeAsync();
        await host.RunOneAsync();
        await host.RunOneAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal((AgentRunStatus.Running, 2, 3), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        Assert.Equal(new CountState(3, 4), run.State.Deserialize(SqliteAgentJson.Default.CountState));
        await host.AdvanceAsync(LeaseLapse);
        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 4), (run.Status, run.Totals.NodeExecutions));
    }

    [Fact]
    public async Task ACancelLiftedAfterItMarkedOnlyTheSegmentTheRunLeft_LeavesTheRunGoingOn_AndItReadsItsOwnEnd()
    {
        await using var host = SqliteAgentHost.Start(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<SqliteCounterAgent, CountState>(new CountState(1, 2));
        await host.RunOneAsync();
        var (rollOver, _) = await host.RunOneWithoutOutcomeAsync();
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        Assert.Equal(ControlCancelResult.Cancelled, await SweepOneSegmentAsync(host.Store, cancel.ControlId, runId, host.Now));
        await host.Operator.LiftControlAsync(cancel.ControlId, "bob");

        await host.AdvanceAsync(LeaseLapse);

        Assert.Equal(JobState.Cancelled, (await host.Store.GetJobAsync(rollOver.JobId))!.State);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 2, 2), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
    }

    /// <summary>
    /// A cancel's sweep reads the run's one segment, the run rolls over with no crash, and the sweep then marks the
    /// segment the run left. The mark is per segment, so once the cancel is lifted the run goes on in its new segment
    /// and completes.
    /// </summary>
    [Fact]
    public async Task ACancelSweepThatMarksTheSegmentARollOverLeftAfterItReadTheSegments_ThenTheLift_LetsTheRunComplete()
    {
        await using var host = SqliteAgentHost.Start(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<SqliteCounterAgent, CountState>(new CountState(1, 2));
        var (root, rootOutput) = await host.RunOneWithoutOutcomeAsync();
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        var marks = new List<ControlCancelResult>();
        var rollingOver = MarkHookedStore.Wrap(host.Store, async mark =>
        {
            if (marks.Count == 0)
            {
                Assert.Equal(OutcomeResult.Applied, await host.Store.ReportOutcomeAsync(
                    root.JobId, "sqlite-agents-step", root.Attempt, new JobOutcome.Success(), host.Now, output: rootOutput));
                await host.RunOneAsync();
            }
            var marked = await mark();
            marks.Add(marked);
            return marked;
        });

        var (sweep, sweepOutput) = await host.RunOneWithoutOutcomeAsync(rollingOver);
        Assert.Equal("agent-control-sweep", sweep.WireName);
        Assert.Equal(OutcomeResult.Applied, await host.Store.ReportOutcomeAsync(
            sweep.JobId, "sqlite-agents-step", sweep.Attempt, new JobOutcome.Success(), host.Now, output: sweepOutput));
        Assert.Equal([ControlCancelResult.Cancelled], marks);
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.AdvanceAsync(LeaseLapse);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 2, 2), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.Equal(JobState.Succeeded, slot.State));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Drain)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task AnExecutionControlOnTheNodeBeforeARollOver_ReachesTheNextSegmentsRoot_BeforeItsRollOverSlotCommits(ControlVerb verb)
    {
        await using var host = SqliteAgentHost.Start(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<SqliteCounterAgent, CountState>(new CountState(1, 3));
        var root = Assert.Single((await host.Store.GetWorkflowAsync(runId))!.Members).JobId;
        await host.RunOneAsync();
        await host.RunOneWithoutOutcomeAsync();
        var segments = await ((IRunIndexStore)host.Store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 10);
        var next = Assert.Single(segments, s => s != runId);
        Assert.Equal(JobState.Scheduled, Assert.Single((await host.Store.GetWorkflowAsync(next))!.Members).State);
        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(root)));

        await host.AdvanceAsync(LeaseLapse);

        Assert.Equal(["Count"], host.Log.Nodes);
        var run = (await host.Agents.GetRunAsync(runId))!;
        switch (verb)
        {
            case ControlVerb.Cancel:
                Assert.Equal(AgentRunStatus.Cancelled, run.Status);
                break;
            case ControlVerb.Disable:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (run.Status, run.Wait?.Reason));
                break;
            case ControlVerb.Drain:
                Assert.Equal(AgentRunStatus.Drained, run.Status);
                break;
            case ControlVerb.Quarantine:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Quarantined), (run.Status, run.Wait?.Reason));
                break;
        }
    }

    [Fact]
    public async Task AWaitHeldAfterAKilledAttemptClaimedItsSignalAndAppendedTheRollOver_HandsTheSignalToTheNodeAfterTheLift()
    {
        await using var host = SqliteAgentHost.Start(nodesPerSegment: 2);
        var runId = await host.Agents.StartAsync<SqliteCollectorAgent, CollectState>(new CollectState([], 2));
        await host.RunOneAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("alice"), "first"));
        await host.RunOneWithoutOutcomeAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.AdvanceAsync(LeaseLapse);
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (held.Status, held.Wait?.Reason));

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.AdvanceAsync(LeaseLapse);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("bob"), "second"));
        await host.AdvanceAsync(LeaseLapse);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice", "bob"], run.State.Deserialize(SqliteAgentJson.Default.CollectState)!.Answers);
    }

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static async Task<ControlCancelResult> SweepOneSegmentAsync(IJobStore store, Guid controlId, Guid segment, DateTimeOffset now)
    {
        var marked = await ((IAgentControlStore)store).MarkWorkflowCancelledWhileActiveAsync(controlId, segment, now);
        if (marked == ControlCancelResult.Cancelled)
        {
            foreach (var member in (await store.GetWorkflowAsync(segment))!.Members.Where(m => !m.State.IsTerminal()))
            {
                await store.CancelJobAsync(member.JobId, "alice", now);
            }
        }
        return marked;
    }
}
