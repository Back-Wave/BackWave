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
    public async Task WithNoSenderCheck_ATakenSignalHasNoSignalDecisionRecord()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(SignalDisposition.Consumed, Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).Disposition);
        Assert.Empty(await SignalDecisionsAsync(host, runId));
    }

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static async Task ReportSuccessAsync(AgentTestHost host, OrphanAttempt attempt)
        => await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentRunStatus.Cancelled, null)]
    [InlineData(ControlVerb.Drain, AgentRunStatus.Drained, null)]
    [InlineData(ControlVerb.Disable, AgentRunStatus.Waiting, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentRunStatus.Waiting, AgentWaitReason.Quarantined)]
    public async Task AControlCommittedJustAfterTheClaim_EndsOrHoldsTheRunBeforeTheSenderCheck(
        ControlVerb verb, AgentRunStatus status, AgentWaitReason? held)
    {
        var checks = 0;
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: (_, _) => ValueTask.FromResult(Interlocked.Increment(ref checks) > 0));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        checks = 0;
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundDecide = async decide =>
            {
                var decided = await decide();
                await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
                return decided;
            },
        };

        var claimer = await host.RunAttemptWithoutOutcomeAsync("w1", store: store);
        await ReportSuccessAsync(host, claimer);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((status, held), (run.Status, run.Wait?.Reason));
        Assert.Equal(["Ask"], host.Log.Runs.Select(r => r.Node));
        Assert.Equal(0, checks);
        Assert.Empty(await SignalDecisionsAsync(host, runId));
        if (held is not null)
        {
            var successor = (await host.SlotsAsync(runId)).Single(s => !s.State.IsTerminal()).JobId;
            var claimed = Assert.Single(await host.Harness.Store.ListSignalsAsync(runId));
            Assert.Equal((successor, SignalDisposition.Consumed), (claimed.ConsumedBy!.Value, claimed.Disposition));
            Assert.NotEqual(claimer.Job.JobId, successor);
        }
    }

    [Fact]
    public async Task AControlCommittedDuringTheSenderCheck_MakesTheSlotReadTheControlsAndCheckAgain()
    {
        AgentTestHost host = null!;
        AgentControl? moved = null;
        var checks = -1;
        host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: async (_, _) =>
            {
                if (Interlocked.Increment(ref checks) == 1)
                {
                    moved = await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("unrelated")));
                }
                return true;
            });
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        Assert.Equal(0, checks);

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(2, checks);
        var decision = Assert.Single(await SignalDecisionsAsync(host, runId)).Record;
        Assert.Equal((GovernanceDecision.Allow, moved!.Epoch, 1), (decision.Decision!.Value, decision.ControlEpoch!.Value, decision.Attempt!.Value));
    }

    [Fact]
    public async Task ControlsThatMoveUnderEveryOneOfThreeSenderChecks_FailTheAttempt_AndTheRetryDecides()
    {
        AgentTestHost host = null!;
        var checks = -1;
        host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: async (_, _) =>
            {
                var check = Interlocked.Increment(ref checks);
                if (check is >= 1 and <= 3)
                {
                    await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability($"unrelated-{check}")));
                }
                return true;
            });
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        Assert.Equal(0, checks);

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(4, checks);
        Assert.Equal(2, Assert.Single(await SignalDecisionsAsync(host, runId)).Record.Attempt);
    }

    [Fact]
    public async Task ASignalClaimedBeforeAControlHold_PassesToTheHeldSuccessor_WhichDeniesItAfterTheLift_AndTakesTheNextSignal()
    {
        var trusted = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["alice"] = true, ["mallory"] = true };
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: (request, _) => ValueTask.FromResult(trusted.ContainsKey(request.Sender ?? "")));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "mallory"), "m", sender: "mallory");
        trusted.TryRemove("mallory", out _);
        var dies = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundDecide = async decide =>
            {
                await decide();
                throw new SimulatedCrash();
            },
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker", store: dies));
        var claimer = Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).ConsumedBy!.Value;
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        var passed = Assert.Single(await host.Harness.Store.ListSignalsAsync(runId));
        Assert.Equal(SignalDisposition.Consumed, passed.Disposition);
        var successor = passed.ConsumedBy!.Value;
        Assert.NotEqual(claimer, successor);
        Assert.Empty(await SignalDecisionsAsync(host, runId));

        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("approved by alice", run.State.Deserialize(AgentTestJson.Default.ApprovalState)!.Outcome);
        var signals = await host.Harness.Store.ListSignalsAsync(runId);
        var refused = signals.Single(s => s.Sender == "mallory");
        Assert.Equal((successor, SignalDisposition.Denied), (refused.ConsumedBy!.Value, refused.Disposition));
        var denial = (await SignalDecisionsAsync(host, runId)).Select(r => r.Record).Single(r => r.RelatedId == refused.SignalId);
        Assert.Equal((GovernanceDecision.Deny, successor, 1), (denial.Decision!.Value, denial.ExecutionId!.Value, denial.Attempt!.Value));
        var taken = signals.Single(s => s.Sender == "alice");
        Assert.Equal((successor, SignalDisposition.Consumed), (taken.ConsumedBy!.Value, taken.Disposition));
    }

    [Fact]
    public async Task AHoldAfterTheSlotDeniedOneSignalAndClaimedTheNext_PassesTheClaimedSignalToTheSuccessor()
    {
        var trusted = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["alice"] = true, ["mallory"] = true };
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: (request, _) => ValueTask.FromResult(trusted.ContainsKey(request.Sender ?? "")));
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Deploy);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "mallory"), "m", sender: "mallory");
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a", sender: "alice");
        trusted.TryRemove("mallory", out _);
        var decisions = 0;
        var dies = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundDecide = async decide =>
            {
                var decided = await decide();
                return ++decisions == 2 ? throw new SimulatedCrash() : decided;
            },
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker", store: dies));
        var slot = (await host.Harness.Store.ListSignalsAsync(runId)).Single(s => s.Sender == "mallory").ConsumedBy!.Value;
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["approved by alice"], host.Log.Notes);
        var signals = await host.Harness.Store.ListSignalsAsync(runId);
        var refused = signals.Single(s => s.Sender == "mallory");
        Assert.Equal((slot, SignalDisposition.Denied), (refused.ConsumedBy!.Value, refused.Disposition));
        var taken = signals.Single(s => s.Sender == "alice");
        Assert.Equal(SignalDisposition.Consumed, taken.Disposition);
        Assert.NotEqual(slot, taken.ConsumedBy);
    }

    private static async Task<IReadOnlyList<GovernanceRecordRow>> SignalDecisionsAsync(AgentTestHost host, Guid runId)
        => await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.SignalDecision });
}
