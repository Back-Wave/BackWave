using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentFanOutTests
{
    [Theory]
    [InlineData(ControlVerb.Drain, "web", AgentRunStatus.Drained)]
    [InlineData(ControlVerb.Cancel, null, AgentRunStatus.Cancelled)]
    public async Task AnExecutionControlOfAnIdListedBeforeTheForkCommits_OutlivesTheCleanup_AndEndsTheRun(
        ControlVerb verb, string? branch, AgentRunStatus status)
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteSurveyAgent, NapState>(new NapState("start"));
        await host.RunOneAsync();
        var listed = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == branch).ExecutionId;
        Assert.Null(await host.Store.GetJobAsync(listed));
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Execution(listed), RunId = runId, Actor = "alice", Reason = "incident",
        });

        await host.Store.DeleteOrphanedControlsAsync();
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(status, run.Status);
        Assert.Empty(run.Pending);
        Assert.DoesNotContain("Merge", host.Log.Nodes);
    }
}
