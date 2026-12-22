using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// A fan-out on SQL Server: an Execution Cancel of the pending join ends the run cancelled, runs no branch, and
/// leaves no slot live, with or without a branch that a Disable holds, and also when the run listed the join before a
/// Disable reached the slot that appends it. An Execution Drain of a branch runs every branch and ends the run drained
/// at the join.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerAgentFanOutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionCancelOfThePendingJoin_EndsTheRunCancelled_AndNoNodeRunsAfterIt(bool heldBranch)
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSurveyAgent, NapState>(new NapState("start"));
        await host.RunOneAsync();
        await host.RunOneAsync();
        AgentControl? disable = null;
        if (heldBranch)
        {
            var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;
            disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
            await host.AdvanceAsync(TimeSpan.Zero);
        }
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null);
        Assert.Equal("Merge", join.Node);
        var ranBefore = host.Log.Nodes;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join.ExecutionId)));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        await AssertEndedCancelledAsync();
        if (disable is not null)
        {
            await host.Operator.LiftControlAsync(disable.ControlId, "bob");
            await host.AdvanceAsync(TimeSpan.FromSeconds(10));
            await AssertEndedCancelledAsync();
        }

        async Task AssertEndedCancelledAsync()
        {
            var run = (await host.Agents.GetRunAsync(runId))!;
            Assert.Equal(AgentRunStatus.Cancelled, run.Status);
            Assert.Empty(run.Pending);
            Assert.Equal(ranBefore, host.Log.Nodes);
            Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
        }
    }

    [Fact]
    public async Task AnExecutionCancelOfAJoinListedBeforeADisableReachedItsFork_EndsTheRunCancelled_AndNoNodeRunsAfterTheLift()
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSurveyAgent, NapState>(new NapState("start"));
        await host.RunOneAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Empty(host.Log.Nodes);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join)));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Empty(run.Pending);
        Assert.Empty(host.Log.Nodes);
        Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Fact]
    public async Task AnExecutionDrainOfOneBranch_RunsEveryBranch_AndEndsTheRunDrainedAtTheJoin()
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSurveyAgent, NapState>(new NapState("start"));
        await host.RunOneAsync();
        await host.RunOneAsync();
        var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(web)));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Drained, run.Status);
        Assert.Empty(run.Pending);
        Assert.Equal(["Search", "Search"], host.Log.Nodes);
        Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(ControlVerb.Drain, "web", AgentRunStatus.Drained)]
    [InlineData(ControlVerb.Cancel, null, AgentRunStatus.Cancelled)]
    public async Task AnExecutionControlOfAnIdListedBeforeTheForkCommits_OutlivesTheCleanup_AndEndsTheRun(
        ControlVerb verb, string? branch, AgentRunStatus status)
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSurveyAgent, NapState>(new NapState("start"));
        await host.RunOneAsync();
        var listed = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == branch).ExecutionId;
        Assert.Null(await host.Store.GetJobAsync(listed));
        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(listed)) with { RunId = runId });

        await ((IAgentControlStore)host.Store).DeleteOrphanedControlsAsync();
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(status, run.Status);
        Assert.Empty(run.Pending);
        Assert.DoesNotContain("Merge", host.Log.Nodes);
    }

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };
}
