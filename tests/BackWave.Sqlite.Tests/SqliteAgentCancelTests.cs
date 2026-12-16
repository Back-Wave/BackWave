using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentCancelTests
{
    [Fact]
    public async Task AnOperatorCancelOfARunThatWaitsOnASignal_EndsItCancelled_WithEverySlotTerminal()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteCollectorAgent, CollectState>(new CollectState([], 1));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);
        Assert.Contains((await host.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident",
        });
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Empty(run.Pending);
        Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
        Assert.Equal(["Collect"], host.Log.Nodes);
    }
}
