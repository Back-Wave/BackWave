using System.Collections.Concurrent;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentSignalSenderTests
{
    private static readonly ApprovalState Deploy = new("deploy", null);

    [Fact]
    public async Task ASenderTheCheckRefusesWhenTheRunTakesTheSignal_IsClaimedDenied_AndTheRunWaitsForTheNextSignal()
    {
        var trusted = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["alice"] = true, ["mallory"] = true };
        var host = new AgentTestHost(checkSignal: (request, _) => ValueTask.FromResult(trusted.ContainsKey(request.Sender ?? "")));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "mallory"), "m", sender: "mallory"));
        trusted.TryRemove("mallory", out _);

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Notes);
        var refused = Assert.Single(await host.Harness.Store.ListSignalsAsync(runId));
        Assert.Equal(SignalDisposition.Denied, refused.Disposition);
        var denial = Assert.Single(await SignalDecisionsAsync(host, runId)).Record;
        Assert.Equal(GovernanceDecision.Deny, denial.Decision);
        Assert.Equal("sender-denied", denial.ReasonCode);
        Assert.Equal(refused.SignalId, denial.RelatedId);
        Assert.Equal(refused.ConsumedBy, denial.ExecutionId);
        Assert.Equal("mallory", denial.Actor);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice"));
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("approved by alice", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(["approved by alice"], host.Log.Notes);
        var taken = (await host.Harness.Store.ListSignalsAsync(runId)).Single(s => s.Sender == "alice");
        Assert.Equal(SignalDisposition.Consumed, taken.Disposition);
        var allowed = (await SignalDecisionsAsync(host, runId)).Select(r => r.Record).Single(r => r.RelatedId == taken.SignalId);
        Assert.Equal(GovernanceDecision.Allow, allowed.Decision);
        Assert.Equal("sender-allowed", allowed.ReasonCode);
    }

    [Fact]
    public async Task ASenderCheckThatThrowsWhenTheRunTakesTheSignal_DeniesIt()
    {
        var failing = false;
        var host = new AgentTestHost(checkSignal: (_, _) => failing ? throw new TimeoutException("directory down") : ValueTask.FromResult(true));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        failing = true;

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(SignalDisposition.Denied, Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).Disposition);
        var denial = Assert.Single(await SignalDecisionsAsync(host, runId)).Record;
        Assert.Equal(GovernanceDecision.Deny, denial.Decision);
        Assert.Equal("sender-check-failed", denial.ReasonCode);
    }

    [Fact]
    public async Task ARetryAfterTheSenderDecision_ReadsTheRecordedDecisionBack_SoTheSignalIsJudgedOnce()
    {
        var trusted = true;
        var host = new AgentTestHost(checkSignal: (_, _) => ValueTask.FromResult(trusted));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");

        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        trusted = false;
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("approved by alice", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(SignalDisposition.Consumed, Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).Disposition);
        var decision = Assert.Single(await SignalDecisionsAsync(host, runId)).Record;
        Assert.Equal(GovernanceDecision.Allow, decision.Decision);
        Assert.Equal(killed.Job.Attempt, decision.Attempt);
    }

    [Fact]
    public async Task WithNoSenderCheck_EveryTakenSignalStillHasAnAllowRecord()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        var decision = Assert.Single(await SignalDecisionsAsync(host, runId)).Record;
        Assert.Equal(GovernanceDecision.Allow, decision.Decision);
        Assert.Equal("no-sender-check", decision.ReasonCode);
    }

    private static async Task<IReadOnlyList<GovernanceRecordRow>> SignalDecisionsAsync(AgentTestHost host, Guid runId)
        => await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.SignalDecision });
}
