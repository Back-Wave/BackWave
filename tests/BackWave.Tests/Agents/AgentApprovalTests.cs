using System.Text;
using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Tests.Agents;

public sealed class AgentApprovalTests
{
    private static readonly RefundState Refund500 = new("order-7", 500m);

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromDays(7);

    /// <summary>A refund of up to 100 is allowed; a larger one needs an approval, and any approver's approval meets it.</summary>
    private static GovernanceBuilder Approvals(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m || r.Approver is not null
                ? PolicyDecision.Allow
                : PolicyDecision.RequireApproval($"a refund of {r.Effect.Amount} is over 100"));

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string? OutcomeOf(AgentRun run) => run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome;

    /// <summary>Starts a run of <paramref name="state"/>, runs it until it waits for an approval, and returns the approval it waits on.</summary>
    /// <summary>
    /// A refund over 100 needs an approval, and any approver's approval meets it until <paramref name="strict"/>
    /// says bob's no longer does.
    /// </summary>
    private static GovernanceBuilder StrictAboutBobLater(GovernanceBuilder governance, Func<bool> strict) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m ? PolicyDecision.Allow
                : r.Approver is null ? PolicyDecision.RequireApproval($"a refund of {r.Effect.Amount} is over 100")
                : r.Approver == "bob" && strict() ? PolicyDecision.ApproverInsufficient("bob may no longer approve refunds")
                : PolicyDecision.Allow);

    /// <summary>
    /// Lapses the lease of the attempt that runs slot <paramref name="slotId"/>, and runs its retry to success: once
    /// bob's approval no longer meets the policy, the retry turns it away, so the run waits on the same hash again.
    /// </summary>
    private static async Task RetryTurningBobAwayAsync(AgentTestHost host, Guid slotId)
    {
        var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromMinutes(1);
        await host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition());
        var retryAt = (await host.Harness.Store.GetJobAsync(slotId))!.DueTime;
        var retry = await host.RunAttemptWithoutOutcomeAsync("retry-worker", new ManualClock { Now = retryAt }, claimAt: retryAt);
        Assert.Equal(slotId, retry.Job.JobId);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            retry.Job.JobId, retry.WorkerId, retry.Job.Attempt, new JobOutcome.Success(), retryAt, output: retry.Output));
    }

    private static async Task<(Guid RunId, AgentPendingApproval Approval)> WaitingAsync(
        AgentTestHost host, RefundState state, AgentStartOptions? options = null)
    {
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(state, options);
        await host.DrainAsync();
        return (runId, await PendingAsync(host, runId));
    }

    private static async Task<AgentPendingApproval> PendingAsync(AgentTestHost host, Guid runId)
    {
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (run.Status, run.Wait?.Reason));
        return run.Wait!.Approval!;
    }

    private static void AssertSamePending(AgentPendingApproval expected, AgentPendingApproval actual)
        => Assert.Equal(
            (expected.ActionId, expected.Effect, expected.ActionHash, expected.Parameters.GetRawText()),
            (actual.ActionId, actual.Effect, actual.ActionHash, actual.Parameters.GetRawText()));

    private static async Task<AgentRun> FinishAsync(AgentTestHost host, Guid runId)
    {
        await host.DrainAsync();
        return (await host.Agents.GetRunAsync(runId))!;
    }

    private static async Task<IReadOnlyList<GovernanceRecord>> DecisionsAsync(AgentTestHost host, Guid runId)
        => [.. (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision }))
            .Select(r => r.Record)];

    private static async Task<IReadOnlyList<InboxSignal>> SignalsAsync(AgentTestHost host, Guid runId)
        => await ((ISignalInboxStore)host.Harness.Store).ListSignalsAsync(runId);

    [Fact]
    public async Task AWorkflowCancelOfARunThatWaitsForAnApproval_IsRefused_AndTheRunStillTakesTheApproval()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var slots = await host.SlotsAsync(runId);

        var result = await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowAsync(runId, "mallory");

        Assert.Equal((true, 0, 0), (result.Found, result.CancelledImmediately, result.CancellationRequested));
        Assert.Contains(nameof(AgentOperator), result.Refusal);
        Assert.Equal(slots.Select(s => s.State), (await host.SlotsAsync(runId)).Select(s => s.State));
        foreach (var slot in slots)
        {
            Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(slot.JobId.ToString()));
        }
        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal(AgentRunStatus.Completed, (await FinishAsync(host, runId)).Status);
        Assert.Single(host.Ledger.Refunds);
    }

    public static TheoryData<ControlVerb, bool> HoldsAndScopes => new()
    {
        { ControlVerb.Disable, false }, { ControlVerb.Disable, true }, { ControlVerb.Quarantine, false }, { ControlVerb.Quarantine, true },
    };

    [Theory]
    [MemberData(nameof(HoldsAndScopes))]
    public async Task ARunHeldWhileItWaitsForAnApproval_StillShowsTheApprovalAndItsExecution_SoAnApproverCanAnswerIt(ControlVerb verb, bool byTenant)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500, new AgentStartOptions { Attributes = ScopeAttributes.Empty.With("tenant", "globex") });
        var execution = (await host.Agents.GetRunAsync(runId))!.Wait!.ExecutionId;
        var hold = await host.Operator.ApplyControlAsync(
            Control(verb, byTenant ? AgentControlScope.Attribute("tenant", "globex") : AgentControlScope.Run(runId)));
        await host.DrainAsync();

        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Waiting, verb == ControlVerb.Quarantine ? AgentWaitReason.Quarantined : AgentWaitReason.Paused, execution),
            (held.Status, held.Wait!.Reason, held.Wait.ExecutionId));
        AssertSamePending(approval, held.Wait.Approval!);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, held.Wait.Approval!.ActionHash, "bob"));
        await host.DrainAsync();
        Assert.Empty(host.Ledger.Refunds);
        await host.Operator.EndControlAsync(hold.ControlId, "alice");
        var run = await FinishAsync(host, runId);
        Assert.Equal((AgentRunStatus.Completed, "succeeded refund-1"), (run.Status, OutcomeOf(run)));
        Assert.Single(host.Ledger.Refunds);
    }

    [Fact]
    public async Task AnEffectThatNeedsAnApproval_WaitsOnItsHash_AndTheApprovalDispatchesItOnce()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var started = host.Harness.Now;

        var (runId, approval) = await WaitingAsync(host, Refund500);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(started + DefaultTimeout, run.Wait!.Until);
        Assert.Equal("payments.refund", approval.Effect);
        Assert.Equal(run.History[0].ExecutionId, approval.ActionId);
        Assert.Matches("^[0-9a-f]{64}$", approval.ActionHash);
        Assert.Equal(("order-7", 500m), (approval.Parameters.GetProperty("orderId").GetString(), approval.Parameters.GetProperty("amount").GetDecimal()));
        var request = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal(
            (GovernanceDecision.RequireApproval, "approval-required", approval.ActionHash, approval.ActionId),
            (request.Decision!.Value, request.ReasonCode!, request.ActionHash!, request.ActionId!.Value));
        Assert.Empty(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        run = await FinishAsync(host, runId);

        Assert.Equal((AgentRunStatus.Completed, "succeeded refund-1"), (run.Status, OutcomeOf(run)));
        var signal = Assert.Single(await SignalsAsync(host, runId));
        Assert.Equal(($"approval:{approval.ActionHash}", "bob"), (signal.WaitKey, signal.Sender));
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal([GovernanceDecision.RequireApproval, GovernanceDecision.Allow], decisions.Select(d => d.Decision!.Value));
        Assert.Equal((signal.SignalId, approval.ActionHash, approval.ActionId), (decisions[1].ApprovalId!.Value, decisions[1].ActionHash!, decisions[1].ActionId!.Value));
        Assert.Equal([null, "bob"], decisions.Select(d => d.Approver));
        var outcome = Assert.Single(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.Outcome }));
        Assert.Null(outcome.Record.Approver);
        Assert.Equal(approval.ActionId.ToString("D"), Assert.Single(host.Ledger.Calls).Key);
        Assert.Empty(host.Ledger.Undecided);
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.Conflict, await host.Agents.RejectAsync(runId, approval.ActionHash, "bob", "no"));
        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.ApproveAsync(runId, approval.ActionHash, "carol"));
        Assert.Single(await SignalsAsync(host, runId));
    }

    [Fact]
    public async Task APurgeUnderAShortRetention_WhileTheRunWaits_KeepsTheRequest_SoTheApprovalStillLands()
    {
        var retention = TimeSpan.FromDays(1);
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        await AgentGovernance.PurgeAsync(host.Harness.Store, host.Harness.Now + retention + TimeSpan.FromSeconds(1), retention, CancellationToken.None);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);
        Assert.Equal((AgentRunStatus.Completed, "succeeded refund-1"), (run.Status, OutcomeOf(run)));
        Assert.Equal(
            [GovernanceDecision.RequireApproval, GovernanceDecision.Allow],
            (await DecisionsAsync(host, runId)).Select(d => d.Decision!.Value));
    }

    [Fact]
    public async Task AChangedParameter_ChangesTheHash_AndTheOldApprovalNoLongerMatches()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var changed = EffectRules.ActionHash(approval.ActionId, "payments.refund", Json("""{"orderId":"order-7","amount":501}"""));
        Assert.NotNull(changed);
        Assert.NotEqual(approval.ActionHash, changed);

        Assert.Equal(AgentApprovalResult.NotPending, await host.Agents.ApproveAsync(runId, changed, "bob"));
        await host.DrainAsync();

        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Empty(await SignalsAsync(host, runId));
        Assert.Single(await DecisionsAsync(host, runId));
        Assert.Empty(host.Ledger.Calls);
    }

    [Theory]
    [InlineData("""{"orderId":"order-7","amount":500.00}""")]
    [InlineData("""{"amount":5E2,"orderId":"order-7"}""")]
    public async Task FiveHundredAndFiveHundredPointZeroZero_GiveOneServerHash(string parameters)
    {
        var host = new AgentTestHost(governance: g => Approvals(g));

        var (runId, approval) = await WaitingAsync(host, Refund500 with { Kind = "raw", Raw = parameters });

        Assert.Equal(EffectRules.ActionHash(approval.ActionId, "payments.refund", Json("""{"orderId":"order-7","amount":500}""")), approval.ActionHash);
        var (_, typed) = await WaitingAsync(host, Refund500 with { Amount = 500.00m });
        Assert.Equal(EffectRules.ActionHash(typed.ActionId, "payments.refund", Json("""{"amount":500,"orderId":"order-7"}""")), typed.ActionHash);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal("succeeded refund-1", OutcomeOf(await FinishAsync(host, runId)));
    }

    [Fact]
    public async Task AnApprovalAllowsOneDispatch_AndTheNextProposalOfTheSameRefundNeedsItsOwn()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, first) = await WaitingAsync(host, Refund500 with { Rounds = 2 });
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        await host.DrainAsync();

        var second = await PendingAsync(host, runId);
        Assert.NotEqual(first.ActionId, second.ActionId);
        Assert.NotEqual(first.ActionHash, second.ActionHash);
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.ApproveAsync(runId, first.ActionHash, "carol"));
        await host.DrainAsync();
        AssertSamePending(second, await PendingAsync(host, runId));
        Assert.Single(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, second.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-2", OutcomeOf(run));
        Assert.Equal([first.ActionId.ToString("D"), second.ActionId.ToString("D")], host.Ledger.Calls.Select(c => c.Key));
        var allows = (await DecisionsAsync(host, runId)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal(2, allows.Select(a => a.ApprovalId).Distinct().Count());
    }

    [Fact]
    public async Task AnApprovalThatAnotherActionUsed_IsDeniedAtTheDecision_AndNothingIsDispatched()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var signal = Assert.Single(await SignalsAsync(host, runId));
        var store = host.Harness.Store;
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "other-effect", ReadOnlyMemory<byte>.Empty, "elsewhere", host.Harness.Now), host.Harness.Now);
        var other = Assert.Single(await store.ClaimAsync(new ClaimRequest("other-worker", ["elsewhere"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(
            new GovernanceRecord
            {
                RecordId = GovernanceRecordIds.Derive(other.JobId, GovernanceRecordKind.EffectDecision, other.Attempt),
                Kind = GovernanceRecordKind.EffectDecision,
                ExecutionId = other.JobId,
                Attempt = other.Attempt,
                ActionId = Guid.NewGuid(),
                Decision = GovernanceDecision.Allow,
                ApprovalId = signal.SignalId,
                ControlEpoch = await store.ReadControlEpochAsync(),
            },
            host.Harness.Now));

        var run = await FinishAsync(host, runId);

        Assert.StartsWith("denied: ", OutcomeOf(run));
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal((GovernanceDecision.Deny, "approval-used"), (decisions[^1].Decision!.Value, decisions[^1].ReasonCode!));
        Assert.Null(decisions[^1].ApprovalId);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public void AnApproverLongerThanTheStoreBound_IsCut_SoTheDecisionStillFitsTheStore()
    {
        var bounds = new StoreBounds { MaxGovernanceTextLength = 4 };
        var seed = new AgentSeed(
            Guid.NewGuid(), "a", 1, "d", "a", null, null, new Dictionary<string, string>(), 0, DateTimeOffset.UnixEpoch, new byte[32],
            StateAddress.Of(new byte[32], [1]));
        var verdict = new PolicyVerdict(GovernanceDecision.Allow, "allowed", "allowed", null, null, [], ApprovalId: Guid.NewGuid());

        var decision = AgentGovernance.EffectDecision(
            seed, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), "e", "h", 0, verdict,
            new ApprovalEvidence.Approved(verdict.ApprovalId!.Value, "h", "bartholomew", ApproverChecked: false), bounds);

        Assert.Equal("bart", decision.Approver);
    }

    [Fact]
    public async Task ARevokeAfterTheApproval_AndBeforeTheDispatch_Denies()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        var run = await FinishAsync(host, runId);

        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Contains("revoked", OutcomeOf(run));
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal(
            [(GovernanceDecision.RequireApproval, "approval-required", null), (GovernanceDecision.Deny, "revoked", null)],
            decisions.Select(d => (d.Decision!.Value, d.ReasonCode!, d.Approver)));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AnIneligibleApprover_IsTurnedAwayAtIntake_AndTheRunStaysWaiting()
    {
        var asked = new List<AgentApproverRequest>();
        var seen = new List<string?>();
        var host = new AgentTestHost(governance: g => Approvals(g)
            .Policy<IssueRefund>("approver-is-not-the-requester", r =>
            {
                seen.Add(r.Approver);
                return r.Approver is not null && r.Approver == r.Principal ? PolicyDecision.Deny("self-approval") : PolicyDecision.Allow;
            })
            .CheckApprover((request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(request.Approver != request.Principal);
            }));
        var (runId, approval) = await WaitingAsync(host, Refund500, new AgentStartOptions { Principal = "ann", Subject = "ticket-9" });

        Assert.Equal(AgentApprovalResult.Ineligible, await host.Agents.ApproveAsync(runId, approval.ActionHash, "ann"));
        await host.DrainAsync();

        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Empty(await SignalsAsync(host, runId));
        Assert.Single(await DecisionsAsync(host, runId));
        var request = Assert.Single(asked);
        Assert.Equal(
            (runId, approval.ActionId, "payments.refund", approval.ActionHash, "ann", "ann", "ticket-9"),
            (request.RunId, request.ActionId, request.Effect, request.ActionHash, request.Approver, request.Principal, request.Subject));
        Assert.Empty(request.Attributes);
        Assert.Equal(approval.Parameters.GetRawText(), request.Parameters.GetRawText());
        Assert.Equal(["payments.refund"], request.RequiredCapabilities);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Equal([null, "bob"], seen);
    }

    [Fact]
    public async Task ARetryAfterAnInFlightApprovedRefund_ReusesTheApprovalAndTheKey_AndReportsTheEarlierResult()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        host.Ledger.CrashesLeft = 1;

        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = Assert.Single(await SignalsAsync(host, runId));
        var allows = (await DecisionsAsync(host, runId)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal([(1, signal.SignalId), (2, signal.SignalId)], allows.Select(a => (a.Attempt!.Value, a.ApprovalId!.Value)));
        Assert.Equal([approval.ActionId.ToString("D"), approval.ActionId.ToString("D")], host.Ledger.Calls.Select(c => c.Key));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public async Task ANewExecutionOfAnApprovedAction_ReusesTheApprovalAndTheKey_AfterAKillAndAHold()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        host.Ledger.CrashesLeft = 1;
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = Assert.Single(await SignalsAsync(host, runId));
        var allows = (await DecisionsAsync(host, runId)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal(2, allows.Count);
        Assert.NotEqual(allows[0].ExecutionId, allows[1].ExecutionId);
        Assert.All(allows, a => Assert.Equal((signal.SignalId, approval.ActionId), (a.ApprovalId!.Value, a.ActionId!.Value)));
        Assert.Equal([approval.ActionId.ToString("D"), approval.ActionId.ToString("D")], host.Ledger.Calls.Select(c => c.Key));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public async Task ARerunOfTheSlotThatDecidedAnApprovedRefund_ReusesTheApprovalAndTheKey_AndReportsTheEarlierResult()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Guid decided = default;
        AgentRerunResult? rerun = null;
        host.Ledger.AfterRefund = () =>
        {
            if (rerun is null)
            {
                decided = host.Ledger.Calls[^1].Execution;
                rerun = host.Operator.RerunAsync(decided, "alice", "dispatch hangs").AsTask().GetAwaiter().GetResult();
                throw new SimulatedCrash();
            }
        };

        var run = await FinishAsync(host, runId);

        Assert.Equal(AgentRerunOutcome.Requested, rerun!.Outcome);
        Assert.Equal(JobState.Cancelled, (await host.Harness.Store.GetJobAsync(decided))!.State);
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = Assert.Single(await SignalsAsync(host, runId));
        var allows = (await DecisionsAsync(host, runId)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal(
            [(decided, signal.SignalId, approval.ActionId), (rerun.RerunId!.Value, signal.SignalId, approval.ActionId)],
            allows.Select(a => (a.ExecutionId!.Value, a.ApprovalId!.Value, a.ActionId!.Value)));
        Assert.Equal([approval.ActionId.ToString("D"), approval.ActionId.ToString("D")], host.Ledger.Calls.Select(c => c.Key));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public async Task ARunWaitingForAnApproval_HasNothingToRerun_AndItsApprovalStillDispatchesOnce()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var waiting = (await host.SlotsAsync(runId)).Single(s => s.State == JobState.Scheduled);

        Assert.Equal(AgentRerunOutcome.NotStarted, (await host.Operator.RerunAsync(waiting.JobId, "alice", "stuck")).Outcome);
        Assert.Empty(await host.Operator.RerunRunAsync(runId, "alice", "stuck"));
        AssertSamePending(approval, await PendingAsync(host, runId));

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.RerunRequested }));
    }

    [Fact]
    public async Task ARunWithALongApprovalDeadline_ContinuesAtOnceAfterTheApproval()
    {
        var host = new AgentTestHost(governance: g => Approvals(g).ApprovalTimeout(TimeSpan.FromDays(30)));
        var started = host.Harness.Now;
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(started + TimeSpan.FromDays(30), (await host.Agents.GetRunAsync(runId))!.Wait!.Until);
        await host.Harness.AdvanceAsync(TimeSpan.FromDays(3));
        await PendingAsync(host, runId);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var approvedAt = host.Harness.Now;
        await host.Harness.AdvanceAsync(TimeSpan.Zero);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "succeeded refund-1"), (run.Status, OutcomeOf(run)));
        Assert.Equal(approvedAt, host.Harness.Now);
    }

    [Fact]
    public async Task AnApprovalThatNeverComes_ExpiresAtItsDeadline_AndTheExpiryIsRecorded()
    {
        var host = new AgentTestHost(governance: g => Approvals(g).ApprovalTimeout(TimeSpan.FromDays(2)));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        await host.Harness.AdvanceAsync(TimeSpan.FromDays(2));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Contains("expired", OutcomeOf(run));
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal(
            [(GovernanceDecision.RequireApproval, "approval-required"), (GovernanceDecision.Deny, "approval-expired")],
            decisions.Select(d => (d.Decision!.Value, d.ReasonCode!)));
        Assert.Equal(approval.ActionHash, decisions[1].ActionHash);
        Assert.Empty(host.Ledger.Calls);
        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.NotPending, await host.Agents.ApproveAsync(runId, new string('c', 64), "bob"));
        Assert.Empty(await SignalsAsync(host, runId));
    }

    [Fact]
    public async Task ARejection_DeniesTheEffect_ForTheApproversReason()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.RejectAsync(runId, approval.ActionHash, "carol", "the order shipped"));
        var run = await FinishAsync(host, runId);

        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Contains("the order shipped", OutcomeOf(run));
        Assert.Contains("carol", OutcomeOf(run));
        var decision = (await DecisionsAsync(host, runId))[^1];
        Assert.Equal((GovernanceDecision.Deny, "approval-rejected", "carol"), (decision.Decision!.Value, decision.ReasonCode!, decision.Approver));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task TheRunTakesTheFirstAnswer_ARepeatIsAlreadyPresent_AndAnApproversOtherAnswerConflicts()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.Conflict, await host.Agents.RejectAsync(runId, approval.ActionHash, "bob", "no"));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.RejectAsync(runId, approval.ActionHash, "carol", "no"));

        Assert.Equal("succeeded refund-1", OutcomeOf(await FinishAsync(host, runId)));
        var signals = await SignalsAsync(host, runId);
        Assert.Equal([("bob", SignalDisposition.Consumed), ("carol", (SignalDisposition?)null)], signals.Select(s => (s.Sender, s.Disposition)));
        Assert.Equal(signals[0].SignalId, (await DecisionsAsync(host, runId))[^1].ApprovalId);
    }

    [Fact]
    public async Task TheAnswersTheRunDidNotTake_ExpireWhenTheEffectIsDecided_SoTheyLeaveRoomInTheInbox()
    {
        var host = new AgentTestHost(bounds: StoreBounds.Default with { MaxPendingSignalsPerRun = 2 }, governance: g => Approvals(g));
        var (runId, first) = await WaitingAsync(host, Refund500 with { Rounds = 2 });
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.RejectAsync(runId, first.ActionHash, "carol", "no"));
        await host.DrainAsync();

        var second = await PendingAsync(host, runId);
        Assert.NotEqual(first.ActionHash, second.ActionHash);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.RejectAsync(runId, second.ActionHash, "dave", "no"));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, second.ActionHash, "erin"));
        var carol = (await SignalsAsync(host, runId)).Single(s => s.Sender == "carol");
        Assert.Null(carol.ConsumedBy);
        Assert.True(carol.ExpiresAt <= host.Harness.Now, $"carol's unused answer expires at {carol.ExpiresAt:O}, after {host.Harness.Now:O}");
    }

    [Fact]
    public async Task AnAnswerAfterTheDeadline_IsTooLate_AndStoresNothing_WhileADisableHoldsTheWait()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g).ApprovalTimeout(TimeSpan.FromDays(2)));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(TimeSpan.FromDays(3));
        Assert.Single(await DecisionsAsync(host, runId));

        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));

        Assert.Empty(await SignalsAsync(host, runId));
        await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        var run = await FinishAsync(host, runId);
        Assert.Equal((GovernanceDecision.Deny, "approval-expired"), ((await DecisionsAsync(host, runId))[^1].Decision!.Value, (await DecisionsAsync(host, runId))[^1].ReasonCode!));
        Assert.StartsWith("denied: ", OutcomeOf(run));
    }

    [Fact]
    public async Task AnAnswerPostedJustAfterTheRunDecidedTheEffect_IsTooLate_AndExpires()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, first) = await WaitingAsync(host, Refund500 with { Rounds = 2 });
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundPost = async post =>
            {
                Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
                await host.DrainAsync();
                return await post();
            },
        };
        var racing = new BackWaveClient(store, host.Registry, host.Harness.Client.Clock).Agents(host.Services);

        Assert.Equal(AgentApprovalResult.TooLate, await racing.ApproveAsync(runId, first.ActionHash, "carol"));

        Assert.NotEqual(first.ActionHash, (await PendingAsync(host, runId)).ActionHash);
        var carol = (await SignalsAsync(host, runId)).Single(s => s.Sender == "carol");
        Assert.Null(carol.ConsumedBy);
        Assert.True(carol.ExpiresAt <= host.Harness.Now, $"carol's late answer expires at {carol.ExpiresAt:O}, after {host.Harness.Now:O}");
    }

    [Fact]
    public async Task ALateAnswerWhoseExpiryFails_IsStillTooLate_AndTheFailureIsLogged()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var (runId, first) = await WaitingAsync(host, Refund500 with { Rounds = 2 });
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundPost = async post =>
            {
                Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
                await host.DrainAsync();
                return await post();
            },
            AroundExpire = _ => throw new InvalidOperationException("the signal inbox is unreachable"),
        };
        var logs = new LogCapture();
        var racing = new BackWaveClient(store, host.Registry, host.Harness.Client.Clock)
            .Agents(new WithLogger(host.Services, new Logger<AgentClient>(new CapturingLoggerFactory(logs))));

        Assert.Equal(AgentApprovalResult.TooLate, await racing.ApproveAsync(runId, first.ActionHash, "carol"));

        var logged = Assert.Single(logs.Records);
        Assert.Equal((LogLevel.Warning, 3114), (logged.Level, logged.EventId));
        Assert.Contains(runId.ToString(), logged.Message, StringComparison.Ordinal);
        Assert.Null((await SignalsAsync(host, runId)).Single(s => s.Sender == "carol").ConsumedBy);
    }

    /// <summary>The host's services, with <paramref name="logger"/> as the agent client's logger.</summary>
    private sealed class WithLogger(IServiceProvider services, ILogger<AgentClient> logger) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ILogger<AgentClient>) ? logger : services.GetService(serviceType);
    }

    [Fact]
    public async Task AnAttemptThatLostItsLease_ExpiresNoAnswerOfTheRoundItsRetryOpened()
    {
        var strict = false;
        var host = new AgentTestHost(governance: g => StrictAboutBobLater(g, () => strict));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Guid slotId = default;
        var zombie = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundExpire = async expire =>
            {
                strict = true;
                await RetryTurningBobAwayAsync(host, slotId);
                Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "carol"));
                return await expire();
            },
        };

        await host.RunAttemptWithoutOutcomeAsync("zombie", store: zombie, afterClaim: slot =>
        {
            slotId = slot.JobId;
            return Task.CompletedTask;
        });

        var carol = (await SignalsAsync(host, runId)).Single(s => s.Sender == "carol");
        Assert.True(carol.ExpiresAt > host.Harness.Now, $"carol's answer to the later round expires at {carol.ExpiresAt:O}, by {host.Harness.Now:O}");
        await FinishAsync(host, runId);
        var last = (await DecisionsAsync(host, runId))[^1];
        Assert.Equal((GovernanceDecision.Allow, (Guid?)carol.SignalId), (last.Decision!.Value, last.ApprovalId));
    }

    [Fact]
    public async Task ALateAnswerThatSawTheDecision_ExpiresNoAnswerOfARoundOpenedSince()
    {
        var strict = false;
        var host = new AgentTestHost(governance: g => StrictAboutBobLater(g, () => strict));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        OrphanAttempt? decided = null;
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundPost = async post =>
            {
                decided = await host.RunAttemptWithoutOutcomeAsync("w1");
                return await post();
            },
            AroundExpire = async expire =>
            {
                strict = true;
                await RetryTurningBobAwayAsync(host, decided!.Job.JobId);
                Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "dave"));
                return await expire();
            },
        };
        var racing = new BackWaveClient(store, host.Registry, host.Harness.Client.Clock).Agents(host.Services);

        Assert.Equal(AgentApprovalResult.TooLate, await racing.ApproveAsync(runId, approval.ActionHash, "carol"));

        var signals = await SignalsAsync(host, runId);
        var (carol, dave) = (signals.Single(s => s.Sender == "carol"), signals.Single(s => s.Sender == "dave"));
        Assert.True(carol.ExpiresAt <= host.Harness.Now, $"carol's late answer expires at {carol.ExpiresAt:O}, after {host.Harness.Now:O}");
        Assert.True(dave.ExpiresAt > host.Harness.Now, $"dave's answer to the later round expires at {dave.ExpiresAt:O}, by {host.Harness.Now:O}");
        await FinishAsync(host, runId);
        var last = (await DecisionsAsync(host, runId))[^1];
        Assert.Equal((GovernanceDecision.Allow, (Guid?)dave.SignalId), (last.Decision!.Value, last.ApprovalId));
    }

    [Fact]
    public async Task ASignalWhoseNameChangesBetweenReads_IsPostedUnderTheNameThatWasChecked()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("forever", null));
        await host.DrainAsync();
        ShapeShifter.Reads = 0;

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new ShapeShifter(1), "shift"));

        Assert.Equal(ShapeShifter.FirstName, Assert.Single(await SignalsAsync(host, runId)).WaitKey);
    }

    [Fact]
    public async Task AnAnswerToAnUnknownOrCancelledRun_ChangesNothing_AndABadHashOrApproverThrows()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.ApproveAsync(runId, approval.ActionHash.ToUpperInvariant(), "bob"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.ApproveAsync(runId, approval.ActionHash[1..], "bob"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.ApproveAsync(runId, approval.ActionHash, ""));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.ApproveAsync(runId, approval.ActionHash, "  "));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.RejectAsync(
            runId, approval.ActionHash, "carol", new string('r', host.Harness.Store.Bounds.MaxGovernanceTextLength + 1)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.ApproveAsync(
            runId, approval.ActionHash, new string('b', host.Harness.Store.Bounds.MaxGovernanceTextLength + 1)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.RejectAsync(runId, approval.ActionHash, "carol", " "));
        Assert.Equal(AgentApprovalResult.RunEnded, await host.Agents.ApproveAsync(Guid.NewGuid(), approval.ActionHash, "bob"));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));

        Assert.Equal(AgentApprovalResult.Refused, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Empty(await SignalsAsync(host, runId));
    }

    [Fact]
    public async Task ARefundWithinTheLimit_NeedsNoApproval_AndItsDecisionNamesNone()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund500 with { Amount = 40m });
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var decision = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.Allow, (Guid?)null), (decision.Decision!.Value, decision.ApprovalId));
    }

    [Theory]
    [InlineData(ControlVerb.Revoke)]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Quarantine)]
    [InlineData(ControlVerb.Disable)]
    public async Task AnExecutionControlOnTheProposingAction_AppliedAfterTheAsk_StopsTheApprovedDispatch(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(approval.ActionId)));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);

        Assert.Empty(host.Ledger.Calls);
        Assert.DoesNotContain(await DecisionsAsync(host, runId), d => d.Decision == GovernanceDecision.Allow);
        Assert.All(await DecisionsAsync(host, runId), d => Assert.Null(d.Approver));
        switch (verb)
        {
            case ControlVerb.Revoke:
                Assert.Equal(AgentRunStatus.Completed, run.Status);
                Assert.StartsWith("denied: ", OutcomeOf(run));
                var denied = (await DecisionsAsync(host, runId))[^1];
                Assert.Equal((GovernanceDecision.Deny, "revoked"), (denied.Decision!.Value, denied.ReasonCode!));
                break;
            case ControlVerb.Cancel:
                Assert.Equal(AgentRunStatus.Cancelled, run.Status);
                break;
            default:
                Assert.Equal(
                    (AgentRunStatus.Waiting, verb == ControlVerb.Quarantine ? AgentWaitReason.Quarantined : AgentWaitReason.Paused),
                    (run.Status, run.Wait?.Reason));
                break;
        }
    }

    [Fact]
    public async Task ADrainOfTheProposingAction_WhileTheRunWaitsForTheApproval_EndsTheRunDrained()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(approval.ActionId)));
        var run = await FinishAsync(host, runId);

        Assert.Equal(AgentRunStatus.Drained, run.Status);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ADrainOfTheWaitingExecution_AppliedBeforeItWaits_EndsTheRunDrainedAtOnce()
    {
        AgentTestHost host = null!;
        var drained = false;
        host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r =>
            {
                if (!drained)
                {
                    drained = true;
                    var waiting = LineageIds.Derive(r.ExecutionId, LineageIds.Next);
                    host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(waiting)) with { RunId = r.RunId }).AsTask().GetAwaiter().GetResult();
                }
                return r.Approver is null ? PolicyDecision.RequireApproval("over 100") : PolicyDecision.Allow;
            }));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund500);
        await host.Harness.AdvanceAsync(TimeSpan.Zero);

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AnApproverThePolicyFindsInsufficient_IsTurnedAway_AndTheRunWaitsForAnotherAnswer()
    {
        var host = new AgentTestHost(governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("managers-approve", r => r switch
            {
                { Effect.Amount: <= 100m } or { Approver: "carol" } => PolicyDecision.Allow,
                { Approver: null } => PolicyDecision.RequireApproval("a refund over 100 needs a manager"),
                _ => PolicyDecision.ApproverInsufficient($"{r.Approver} is not a manager"),
            }));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var until = (await host.Agents.GetRunAsync(runId))!.Wait!.Until;

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.DrainAsync();

        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Equal(until, (await host.Agents.GetRunAsync(runId))!.Wait!.Until);
        Assert.Empty(host.Ledger.Calls);
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal(
            [(GovernanceDecision.RequireApproval, "approval-required"), (GovernanceDecision.RequireApproval, "approval-insufficient")],
            decisions.Select(d => (d.Decision!.Value, d.ReasonCode!)));
        var bob = Assert.Single(await SignalsAsync(host, runId));
        Assert.Equal((null, bob.SignalId, "bob"), (decisions[1].ApprovalId, decisions[1].RelatedId, decisions[1].Approver));

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "carol"));
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var carol = (await SignalsAsync(host, runId)).Single(s => s.Sender == "carol");
        var allowed = (await DecisionsAsync(host, runId))[^1];
        Assert.Equal((GovernanceDecision.Allow, carol.SignalId, "carol"), (allowed.Decision!.Value, allowed.ApprovalId!.Value, allowed.Approver));
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task APolicyThatRequiresAnApproval_IsMetByTheFirstApproval_WithoutReadingTheApprover()
    {
        var host = new AgentTestHost(governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r => r.Effect.Amount > 100m ? PolicyDecision.RequireApproval("a refund over 100") : PolicyDecision.Allow));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var run = await FinishAsync(host, runId);

        Assert.Equal((AgentRunStatus.Completed, "succeeded refund-1"), (run.Status, OutcomeOf(run)));
        var bob = Assert.Single(await SignalsAsync(host, runId));
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal(
            [(GovernanceDecision.RequireApproval, "approval-required"), (GovernanceDecision.Allow, "allowed")],
            decisions.Select(d => (d.Decision!.Value, d.ReasonCode!)));
        Assert.Equal(bob.SignalId, decisions[1].ApprovalId);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task WithNoApproverCheck_TheSignalCheckVetsTheApprover()
    {
        var asked = new List<AgentSignalRequest>();
        var host = new AgentTestHost(
            checkSignal: (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(request.Sender != "mallory");
            },
            governance: g => Approvals(g));
        var (runId, approval) = await WaitingAsync(host, Refund500);

        Assert.Equal(AgentApprovalResult.Ineligible, await host.Agents.ApproveAsync(runId, approval.ActionHash, "mallory"));
        await host.DrainAsync();

        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Empty(await SignalsAsync(host, runId));
        var request = Assert.Single(asked);
        Assert.Equal((runId, $"approval:{approval.ActionHash}", "mallory"), (request.RunId, request.Signal, request.Sender));

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal("succeeded refund-1", OutcomeOf(await FinishAsync(host, runId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApproval_IsJudgedByCheckApprover_NotByACheckSignalForNamedSignals(bool heldWhileAnswered)
    {
        var signalChecks = new List<AgentSignalRequest>();
        var host = new AgentTestHost(
            checkSignal: (request, _) =>
            {
                signalChecks.Add(request);
                return ValueTask.FromResult(request.Signal == "ops-note");
            },
            gates: AgentTestHost.AllowEverything,
            governance: g => Approvals(g).CheckApprover((_, _) => ValueTask.FromResult(true)));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        var disable = heldWhileAnswered ? await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId))) : null;

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        if (disable is not null)
        {
            await host.DrainAsync();
            Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
            await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        }
        var run = await FinishAsync(host, runId);

        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Empty(signalChecks);
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(
            new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.SignalDecision }));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AnApprovalThatNoCheckVetted_SaysSoInItsDecisionRecord(bool withApproverCheck, bool saysUnchecked)
    {
        var host = new AgentTestHost(governance: g =>
        {
            Approvals(g);
            if (withApproverCheck)
            {
                g.CheckApprover((_, _) => ValueTask.FromResult(true));
            }
        });
        var (runId, approval) = await WaitingAsync(host, Refund500);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await FinishAsync(host, runId);

        var allow = (await DecisionsAsync(host, runId))[^1];
        Assert.Equal(GovernanceDecision.Allow, allow.Decision);
        Assert.Equal(saysUnchecked, Encoding.UTF8.GetString(allow.Detail!).Contains("no CheckApprover or CheckSignal checked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAmountWithMoreDigitsThanADoubleHolds_IsBoundToItsExactValue_AndCanBeApproved()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        const string parameters = """{"orderId":"order-7","amount":12345678901234567.89}""";

        var (runId, approval) = await WaitingAsync(host, Refund500 with { Kind = "raw", Raw = parameters });

        Assert.Equal(EffectRules.ActionHash(approval.ActionId, "payments.refund", Json(parameters)), approval.ActionHash);
        Assert.NotEqual(
            approval.ActionHash,
            EffectRules.ActionHash(approval.ActionId, "payments.refund", Json("""{"orderId":"order-7","amount":12345678901234567.88}""")));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        Assert.Equal("succeeded refund-1", OutcomeOf(await FinishAsync(host, runId)));
    }

    [Fact]
    public async Task AnApprovalUsedElsewhere_UnderControlsThatKeepMoving_RetriesTheAttemptWithinTheDecisionBound()
    {
        AgentTestHost host = null!;
        Guid? approvalId = null;
        var attempts = new List<int>();
        host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r =>
            {
                if (approvalId is { } used)
                {
                    attempts.Add(r.Attempt);
                    if (attempts.Count == 3)
                    {
                        UseElsewhereAsync(host, used).GetAwaiter().GetResult();
                    }
                    else if (attempts.Count <= 6)
                    {
                        host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("unrelated"))).AsTask().GetAwaiter().GetResult();
                    }
                }
                return r.Approver is null ? PolicyDecision.RequireApproval("over 100") : PolicyDecision.Allow;
            }));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        approvalId = Assert.Single(await SignalsAsync(host, runId)).SignalId;

        var run = await FinishAsync(host, runId);

        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Equal("approval-used", (await DecisionsAsync(host, runId))[^1].ReasonCode);
        Assert.Empty(host.Ledger.Calls);
        Assert.All(attempts.GroupBy(a => a), decisions => Assert.InRange(decisions.Count(), 1, 4));
    }

    /// <summary>Records an Allow of another action, in another job, that names <paramref name="approvalId"/>.</summary>
    private static async Task UseElsewhereAsync(AgentTestHost host, Guid approvalId)
    {
        var store = host.Harness.Store;
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "other-effect", ReadOnlyMemory<byte>.Empty, "elsewhere", host.Harness.Now), host.Harness.Now);
        var other = Assert.Single(await store.ClaimAsync(new ClaimRequest("other-worker", ["elsewhere"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(
            new GovernanceRecord
            {
                RecordId = GovernanceRecordIds.Derive(other.JobId, GovernanceRecordKind.EffectDecision, other.Attempt),
                Kind = GovernanceRecordKind.EffectDecision,
                ExecutionId = other.JobId,
                Attempt = other.Attempt,
                ActionId = Guid.NewGuid(),
                Decision = GovernanceDecision.Allow,
                ApprovalId = approvalId,
                ControlEpoch = await store.ReadControlEpochAsync(),
            },
            host.Harness.Now));
    }

    [Fact]
    public async Task AHandWrittenSignalNamedLikeAnApproval_IsRefused_AndCannotApproveTheEffect()
    {
        var host = new AgentTestHost(governance: g => Approvals(g).CheckApprover((_, _) => ValueTask.FromResult(false)));
        var (runId, approval) = await WaitingAsync(host, Refund500);
        ForgedApproval.Key = $"approval:{approval.ActionHash}";

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Agents.SignalAsync(
            runId, new ForgedApproval(Approved: true, "mallory", Reason: null, ApproverChecked: true), "forged"));
        await host.DrainAsync();

        AssertSamePending(approval, await PendingAsync(host, runId));
        Assert.Empty(await SignalsAsync(host, runId));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AHandWrittenSignalNamedLikeAChildsEnd_IsRefused()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("forever", null));
        await host.DrainAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Agents.SignalAsync(runId, new ForgedChildEnd("Completed"), "forged"));
        Assert.Empty(await SignalsAsync(host, runId));
    }

    [Fact]
    public async Task ASignalCannotTakeADedupeKeyReservedForApprovals()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("forever", null));
        await host.DrainAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Agents.SignalAsync(runId, new Approve(true, "eve"), $"approval:{new string('a', 64)}"));
        Assert.Empty(await SignalsAsync(host, runId));
    }
}
