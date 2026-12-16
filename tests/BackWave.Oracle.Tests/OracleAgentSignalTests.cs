using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Oracle.Tests;

/// <summary>
/// A run on Oracle that waits for a signal: the signal wakes it once, a repeat of its dedupe key changes nothing,
/// and a signal to the ended run is turned away.
/// </summary>
[Collection("oracle")]
public sealed class OracleAgentSignalTests
{
    [Fact]
    public async Task ARunThatWaitsForASignal_TakesItOnce_AndASignalAfterItEndsIsRunEnded()
    {
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleWaiterAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "oracle-nudge"), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.WaitKey));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new OracleNudge("go"), "nudge-1", sender: "alice"));
        Assert.Equal(AgentSignalResult.AlreadyPresent, await host.Agents.SignalAsync(runId, new OracleNudge("go"), "nudge-1", sender: "alice"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "start then go"), (run.Status, run.State.GetProperty("Path").GetString()));
        Assert.Equal(["Wait", "Wait"], run.History.Select(h => h.Node));
        Assert.Equal(["Wait", "Wait"], host.Log.Nodes);
        var signal = Assert.Single(await ((ISignalInboxStore)host.Store).ListSignalsAsync(runId));
        Assert.Equal(("alice", run.History[^1].ExecutionId), (signal.Sender, signal.ConsumedBy));

        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new OracleNudge("again"), "nudge-2"));
        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new OracleNudge("go"), "nudge-1"));
    }
}

[AgentSignal("oracle-nudge")]
public sealed partial record OracleNudge(string Word);

/// <summary>Waits for a nudge, then completes with its word.</summary>
[Agent("oracle-waiter")]
public partial class OracleWaiterAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<NapState> Wait(NapState state, AgentContext context)
    {
        log.Ran(context);
        return context.Signal<OracleNudge>() is { } nudge
            ? Complete(state with { Path = $"{state.Path} then {nudge.Word}" })
            : Suspend.For<OracleNudge>(state);
    }
}
