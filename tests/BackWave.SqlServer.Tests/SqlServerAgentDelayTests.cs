using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// An agent run on SQL Server, which a deterministic pump drives at instants the test picks. A delay that a Drain
/// wakes while a Disable holds the run keeps its due time when the Drain ends first, and the run ends drained
/// when the Disable ends first.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerAgentDelayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_WaitsUntilItsDueTime_WhenTheDrainEndsFirst(bool disableFirst)
    {
        var host = await SqlServerAgentHost.StartAsync();
        var (runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(host, disableFirst);

        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, delay), (run.Status, run.Wait));
        Assert.Equal(["Sleep"], host.Log.Nodes);

        await host.AdvanceToAsync(delay.Until!.Value);

        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_EndsDrained_WhenTheDisableEndsFirst(bool disableFirst)
    {
        var host = await SqlServerAgentHost.StartAsync();
        var (runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(host, disableFirst);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.AdvanceToAsync(delay.Until!.Value);

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep"], host.Log.Nodes);
    }

    [Fact]
    public async Task ADelayThatEndsBetweenTwoMicroseconds_RunsItsNode_WhenTheClockStandsAtTheDueTimeTheRunReports()
    {
        var host = await SqlServerAgentHost.StartAsync(SqlServerAgentHost.T0.AddTicks(5));
        var runId = await host.Agents.StartAsync<SqlServerSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var due = (await host.Agents.GetRunAsync(runId))!.Wait!.Until!.Value;

        await host.AdvanceToAsync(due).WaitAsync(TimeSpan.FromSeconds(30));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    /// <summary>
    /// A run that waits on its delay, with a run Disable and a run Drain applied in the order
    /// <paramref name="disableFirst"/> names, after the Drain's sweep woke the delay into the Disable's hold.
    /// </summary>
    private static async Task<(Guid RunId, AgentWait Delay, AgentControl Disable, AgentControl Drain)> DelayWokenUnderADisableAsync(
        SqlServerAgentHost host, bool disableFirst)
    {
        var runId = await host.Agents.StartAsync<SqlServerSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var delay = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(new AgentWait(AgentWaitReason.Delay, SqlServerAgentHost.T0 + SqlServerSleeperAgent.Nap), delay);

        var verbs = disableFirst ? new[] { ControlVerb.Disable, ControlVerb.Drain } : [ControlVerb.Drain, ControlVerb.Disable];
        var applied = new Dictionary<ControlVerb, AgentControl>();
        foreach (var verb in verbs)
        {
            applied[verb] = await host.Operator.ApplyControlAsync(
                new AgentControlRequest { Verb = verb, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident" });
        }
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        return (runId, delay, applied[ControlVerb.Disable], applied[ControlVerb.Drain]);
    }
}
