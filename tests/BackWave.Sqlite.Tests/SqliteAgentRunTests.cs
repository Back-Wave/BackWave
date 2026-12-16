using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentRunTests
{
    [Fact]
    public async Task ARun_WaitsOnItsDelay_AndCompletesWhenItIsDue()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteSleeperAgent, NapState>(new NapState("start"));

        await host.AdvanceAsync(TimeSpan.Zero);

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Waiting, new AgentWait(AgentWaitReason.Delay, SqliteAgentHost.T0 + SqliteSleeperAgent.Nap)),
            (waiting.Status, waiting.Wait));
        await host.AdvanceToAsync(waiting.Wait!.Until!.Value);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("slept and woke", run.State.GetProperty("Path").GetString());
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
        Assert.All((await host.Store.GetWorkflowAsync(runId))!.Members, slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Fact]
    public async Task AFanOut_RunsEachBranch_ThenItsJoin_AndCompletes()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteSurveyAgent, NapState>(new NapState("start"));

        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "merged"), (run.Status, run.State.GetProperty("Path").GetString()));
        Assert.Empty(run.Pending);
        Assert.Equal(["Plan", "Merge"], run.History.Where(h => h.Branch is null).Select(h => h.Node));
        Assert.Equal(
            [("docs", "Search"), ("web", "Search")],
            run.History.Where(h => h.Branch is not null).Select(h => (h.Branch!, h.Node)).Order());
        Assert.Equal(["Search", "Search", "Merge"], host.Log.Nodes);
    }

    [Fact]
    public async Task ARunThatWaitsOnASignal_TakesItWhenItComes_AndCompletes()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteCollectorAgent, CollectState>(new CollectState([], 1));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "answer"), (waiting.Status, waiting.Wait?.Reason, waiting.Wait?.WaitKey));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("bob"), "answer-1", sender: "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["bob"], run.State.GetProperty("Answers").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(["Collect", "Collect"], host.Log.Nodes);
        var signal = Assert.Single(await host.Store.ListSignalsAsync(runId));
        Assert.Equal(("answer", "bob", (SignalDisposition?)SignalDisposition.Consumed), (signal.WaitKey, signal.Sender, signal.Disposition));
    }
}
