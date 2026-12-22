using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// A run on SQL Server that waits for a signal: the signal wakes it once, a repeat of its dedupe key changes nothing,
/// and a signal to the ended run is turned away.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerAgentSignalTests
{
    [Fact]
    public async Task ARunThatWaitsForASignal_TakesItOnce_AndASignalAfterItEndsIsRunEnded()
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerWaiterAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "sqlserver-nudge"), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.WaitKey));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new SqlServerNudge("go"), "nudge-1", sender: "alice"));
        Assert.Equal(AgentSignalResult.AlreadyPresent, await host.Agents.SignalAsync(runId, new SqlServerNudge("go"), "nudge-1", sender: "alice"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "start then go"), (run.Status, run.State.GetProperty("Path").GetString()));
        Assert.Equal(["Wait", "Wait"], run.History.Select(h => h.Node));
        Assert.Equal(["Wait", "Wait"], host.Log.Nodes);
        var signal = Assert.Single(await ((ISignalInboxStore)host.Store).ListSignalsAsync(runId));
        Assert.Equal(("alice", run.History[^1].ExecutionId), (signal.Sender, signal.ConsumedBy));

        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new SqlServerNudge("again"), "nudge-2"));
        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new SqlServerNudge("go"), "nudge-1"));
    }
}
