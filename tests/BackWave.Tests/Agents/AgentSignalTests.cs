using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentSignalTests
{
    private static readonly ApprovalState Deploy = new("deploy", null);

    [Fact]
    public async Task ASuspendedRun_ReadsWaitingWithItsSignal_ThenASignalRunsTheNodeAgainWithIt()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        var started = host.Harness.Now;
        await host.DrainAsync();

        var waiting = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Waiting, waiting!.Status);
        Assert.Equal(new AgentWait(AgentWaitReason.Signal, started + ApproverAgent.Patience, "approve") { ExecutionId = waiting.Pending[0].ExecutionId }, waiting.Wait);
        Assert.Equal(["Ask"], waiting.History.Select(h => h.Node));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "answer-1", sender: "alice"));
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("approved by alice", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(["Ask", "Ask"], run.History.Select(h => h.Node));
        var signal = Assert.Single(await host.Harness.Store.ListSignalsAsync(runId));
        Assert.Equal("alice", signal.Sender);
        Assert.Equal(run.History[^1].ExecutionId, signal.ConsumedBy);
    }

    [Fact]
    public async Task ASignal_IsStoredWithTheIdTheHostsEntropyMints()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "answer-1"));

        Assert.Equal(entropy.SignalId, Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).SignalId);
    }

    [Fact]
    public async Task ASignalPostedBeforeTheRunSuspends_IsTakenWhenItSuspends()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "early bird"), "early"));
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("approved by early bird", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(2, (await host.SlotsAsync(runId)).Count);
        Assert.Empty(await host.Harness.Store.ListHoldsAsync(runId));
    }

    [Fact]
    public async Task AKillAfterTheClaim_EveryRetryReadsTheSameSignalBack_AndTheSignalIsTakenOnce()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "alice");

        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        await host.Agents.SignalAsync(runId, new Approve(false, "bob"), "bob");
        await host.DrainAsync();

        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("approved by alice", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(["approved by alice", "approved by alice"], host.Log.Notes);
        Assert.Equal([1, 2], host.Log.Runs.Skip(1).Select(r => r.Attempt));
        var signals = await host.Harness.Store.ListSignalsAsync(runId);
        Assert.Equal(killed.Job.JobId, signals.Single(s => s.DedupeKey == "alice").ConsumedBy);
        Assert.Null(signals.Single(s => s.DedupeKey == "bob").ConsumedBy);
    }

    [Fact]
    public async Task WithNoSignal_TheNodeSeesTheTimeoutAtTheDeadline_AndAnEarlyWakeHoldsAgain()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        var deadline = host.Harness.Now + ApproverAgent.Patience;
        await host.DrainAsync();

        await host.Harness.AdvanceAsync(deadline - host.Harness.Now - TimeSpan.FromSeconds(30));
        var early = Assert.Single(await host.Harness.Store.ListHoldsAsync(runId)).SuccessorJobId;
        Assert.Equal(RescheduleResult.Rescheduled, await host.Harness.Store.RescheduleAsync(early, host.Harness.Now, "operator", host.Harness.Now));
        await host.Harness.RunDueAsync();
        Assert.Equal(2, (await host.Harness.Store.ListHoldsAsync(runId)).Count);

        await host.Harness.AdvanceAsync(deadline - host.Harness.Now - TimeSpan.FromTicks(1));
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Notes);

        await host.Harness.AdvanceAsync(TimeSpan.FromTicks(1));
        var run = await host.Agents.GetRunAsync(runId);
        Assert.Equal(AgentRunStatus.Completed, run!.Status);
        Assert.Equal("timed out", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        Assert.Equal(["timed out"], host.Log.Notes);
    }

    [Fact]
    public async Task ARunThatWaitsForever_IsNotPurged_AndItsWakeIsUsedOnce()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("forever", null));
        await host.DrainAsync();
        var store = host.Harness.Store;

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddYears(10), 1_000));
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Null((await host.Agents.GetRunAsync(runId))!.Wait!.Until);

        await host.Agents.SignalAsync(runId, new Approve(false, "carol"), "carol");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        var wake = Assert.Single(await store.ListHoldsAsync(runId)).SuccessorJobId;
        Assert.Equal(RescheduleResult.NotReschedulable, await store.RescheduleAsync(wake, host.Harness.Now, "operator", host.Harness.Now));
    }

    [Fact]
    public async Task ARepeatIsAlreadyPresent_AChangedSignalConflicts_AndThePostPastTheCapIsInboxFull()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("forever", null));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(false, "dave"), "k0"));
        Assert.Equal(AgentSignalResult.AlreadyPresent, await host.Agents.SignalAsync(runId, new Approve(false, "dave"), "k0"));
        Assert.Equal(AgentSignalResult.Conflict, await host.Agents.SignalAsync(runId, new Approve(true, "dave"), "k0"));
        var cap = host.Harness.Store.Bounds.MaxPendingSignalsPerRun;
        for (var i = 1; i < cap; i++)
        {
            Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "eve"), $"k{i}"));
        }
        Assert.Equal(AgentSignalResult.InboxFull, await host.Agents.SignalAsync(runId, new Approve(true, "eve"), $"k{cap}"));
        Assert.Equal(cap, (await host.Harness.Store.ListSignalsAsync(runId)).Count);
        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(Guid.NewGuid(), new Approve(true, "eve"), "k"));
    }

    [Fact]
    public async Task AfterARunCancel_APostIsRunEnded_EvenWhileACancelledSlotStillRuns()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        var running = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("busy-worker", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));

        var cancelled = await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowMembersAsync(runId, "operator", null, default);
        Assert.Equal(1, cancelled.CancellationRequested);
        Assert.Equal(JobState.Leased, (await host.Harness.Store.GetJobAsync(running.JobId))!.State);

        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "late"));
        Assert.Empty(await host.Harness.Store.ListSignalsAsync(runId));
    }

    [Fact]
    public async Task TheAppsSignalCheck_RejectsASignalEarly_AndStoresNothing()
    {
        var host = new AgentTestHost(checkSignal: (request, _) => ValueTask.FromResult(request.Sender != "mallory"));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);

        Assert.Equal(AgentSignalResult.Rejected, await host.Agents.SignalAsync(runId, new Approve(true, "mallory"), "m", sender: "mallory"));
        Assert.Empty(await host.Harness.Store.ListSignalsAsync(runId));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice"));
    }

    [Fact]
    public async Task ASignalNoAgentLists_IsRefusedBeforeItIsPosted()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Agents.SignalAsync(runId, new Unlisted("hi"), "u"));

        Assert.Contains(nameof(Unlisted), refused.Message);
        Assert.Empty(await host.Harness.Store.ListSignalsAsync(runId));
    }

    [Fact]
    public async Task ARunCancelledWhileItsWaitingSlotDecides_ReadsCancelled_AndWaitReturns()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await RunWithOutcomeAsync(host, "w0");

        var waiting = await RunWithOutcomeAsync(host, "w1", afterClaim: async _ =>
            await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowMembersAsync(runId, "operator", null, default));

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.WaitAsync(runId, cancellationToken: timeout.Token)).Status);
        Assert.Empty(await host.Harness.Store.ListHoldsAsync(runId));
        Assert.Equal(JobState.Succeeded, (await host.Harness.Store.GetJobAsync(waiting.Job.JobId))!.State);
    }

    [Fact]
    public async Task AWaitingSlotWithAPendingCancel_PastItsDeadline_EndsTheRun_AndTheNodeSeesNoTimeout()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await RunWithOutcomeAsync(host, "w0");
        var late = new ManualClock { Now = host.Harness.Now + ApproverAgent.Patience + TimeSpan.FromSeconds(1) };

        await RunWithOutcomeAsync(host, "w1", late, async slot =>
            await host.Harness.Store.CancelJobAsync(slot.JobId, "operator", host.Harness.Now));

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Notes);
    }

    [Fact]
    public async Task ASignal_IsWrittenWithTheSerializerOfTheRunsOwnAgent()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a"));
        await host.DrainAsync();

        Assert.Equal("approved by alice", (await host.Agents.GetRunAsync(runId))!.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
    }

    [Fact]
    public async Task ASignalToAnIdThatIsNotAnAgentRun_IsRefused_AndAnUnknownIdIsRunEnded()
    {
        var host = new AgentTestHost();
        var plain = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await host.Harness.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = plain, Members = [new NewJob(Guid.NewGuid(), "plain", new byte[] { 1 }, "default", host.Harness.Now)] },
            host.Harness.Now));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Agents.SignalAsync(plain, new Approve(true, "alice"), "a"));

        Assert.Contains("not an agent run", refused.Message);
        Assert.Empty(await host.Harness.Store.ListSignalsAsync(plain));
        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(Guid.NewGuid(), new Approve(true, "alice"), "a"));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentSignalResult.Refused)]
    [InlineData(ControlVerb.Disable, AgentSignalResult.Posted)]
    [InlineData(ControlVerb.Drain, AgentSignalResult.Posted)]
    [InlineData(ControlVerb.Revoke, AgentSignalResult.Posted)]
    public async Task APost_ReadsTheControlsFresh_AndACancelOfTheRunRefusesIt(ControlVerb verb, AgentSignalResult expected)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(
            Deploy, new AgentStartOptions { Attributes = ScopeAttributes.Empty.With("tenant", "acme") });
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = Guid.NewGuid(),
                ScopeKind = ControlScopeKind.Attribute,
                ScopeKey = "tenant",
                ScopeValue = "acme",
                Verb = verb,
                Actor = "another process",
                Reason = "incident",
            },
            null, host.Harness.Now);

        Assert.Equal(expected, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a"));
        Assert.Equal(expected == AgentSignalResult.Posted ? 1 : 0, (await host.Harness.Store.ListSignalsAsync(runId)).Count);
    }

    [Fact]
    public async Task ASignal_StopsCountingAfterTheSignalRetention()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a");
        Assert.Equal(host.Harness.Now + TimeSpan.FromDays(7), Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).ExpiresAt);

        var brief = new AgentTestHost(signalRetention: TimeSpan.FromMinutes(5));
        var briefRun = await brief.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await brief.Agents.SignalAsync(briefRun, new Approve(true, "alice"), "a");
        Assert.Equal(brief.Harness.Now + TimeSpan.FromMinutes(5), Assert.Single(await brief.Harness.Store.ListSignalsAsync(briefRun)).ExpiresAt);
    }

    private static async Task<OrphanAttempt> RunWithOutcomeAsync(
        AgentTestHost host, string workerId, TimeProvider? clock = null, Func<JobRecord, Task>? afterClaim = null)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync(workerId, clock, afterClaim);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, workerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        return attempt;
    }
}
