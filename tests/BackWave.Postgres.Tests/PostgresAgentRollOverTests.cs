using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Postgres.Tests;

/// <summary>
/// A run on Postgres that rolls over to a new segment, where the worker that ran a roll-over slot was killed after the
/// slot created the next segment and before it reported the slot's outcome.
/// </summary>
[Collection("postgres")]
public sealed class PostgresAgentRollOverTests
{
    private static readonly TimeSpan LeaseLapse = PostgresAgentHost.Lease * 2;

    [Fact]
    public async Task ARunThatRollsOverAgain_PastARollOverSlotKilledAfterItsContinue_ReadsItsCurrentState()
    {
        var host = await PostgresAgentHost.StartAsync(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<PostgresCounterAgent, CountState>(new CountState(1, 4));
        await host.RunOneAsync();
        await host.RunOneWithoutOutcomeAsync();
        await host.RunOneAsync();
        await host.RunOneAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal((AgentRunStatus.Running, 2, 3), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        Assert.Equal(new CountState(3, 4), run.State.Deserialize(PostgresAgentJson.Default.CountState));
        await host.AdvanceAsync(LeaseLapse);
        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 4), (run.Status, run.Totals.NodeExecutions));
    }

    [Fact]
    public async Task ACancelLiftedAfterItMarkedOnlyTheSegmentTheRunLeft_LeavesTheRunGoingOn_AndItReadsItsOwnEnd()
    {
        var host = await PostgresAgentHost.StartAsync(nodesPerSegment: 1);
        var runId = await host.Agents.StartAsync<PostgresCounterAgent, CountState>(new CountState(1, 2));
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

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    /// <summary>What a run Cancel's sweep does to one segment: marks it cancelled while the cancel is active, then cancels its live slots.</summary>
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
