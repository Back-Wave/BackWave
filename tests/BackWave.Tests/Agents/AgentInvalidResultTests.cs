using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed class AgentInvalidResultTests
{
    [Theory]
    [InlineData("delay-to-complete", "A delay runs no node after it. Run one with Next.<Node>(state).")]
    [InlineData("delay-until-to-fail", "A delay runs no node after it. Run one with Next.<Node>(state).")]
    [InlineData("fan-out-of-null", "A fan-out runs 1 to 15 branches, not 0.")]
    [InlineData("join-at-complete", "A fan-out joins at no node. Join at one with Next.<Node>(state).")]
    [InlineData("negative-delay", "A delay is zero or more, not -00:00:01. To run at an instant that may have passed, pass a DateTimeOffset.")]
    [InlineData("negative-timeout", "A signal timeout is zero or more, not -00:00:01.")]
    [InlineData("approval-signal", "Signal ReservedApproval is named 'approval:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', and a name that starts with 'approval:' is reserved for BackWave Agents' own signals.")]
    [InlineData("child-signal", "Signal ForgedChildEnd is named 'child:0193a1b2-0000-7000-8000-0000000000cc', and a name that starts with 'child:' is reserved for BackWave Agents' own signals.")]
    [InlineData("null", "A node returns a result, not null.")]
    [InlineData("nowhere", "It routes to 'Nowhere', which is not a node of agent 'invalid-result'.")]
    public async Task ANodeResultThatCanNeverRun_FailsTheRunAtOnce_WithoutARetry(string path, string reason)
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<InvalidResultAgent, RouteState>(new RouteState(path));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal($"Node 'Decide' returned an invalid result. {reason}", run.FailureReason);
        Assert.Single(host.Log.Runs);
    }

    [Fact]
    public async Task ANodeThatThrowsItsOwnArgumentException_IsRetried()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<InvalidResultAgent, RouteState>(new RouteState("own"));

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Failed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal([1, 2, 3], host.Log.Runs.Select(r => r.Attempt));
    }
}
