using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentEffectTests
{
    private static readonly RefundState Refund40 = new("order-7", 40m);

    private static readonly TimeSpan EngineTimeout = TimeSpan.FromSeconds(5);

    private static AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static RefundState Raw(string parameters, string effect = "payments.refund")
        => new("order-7", 40m, Kind: "raw", Raw: parameters, EffectName: effect);

    private static void WithEngine(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .ExternalEngine<TestPolicyEngine>(EngineTimeout);

    private static async Task<(Guid RunId, AgentRun Run)> RunAsync(AgentTestHost host, RefundState state, AgentStartOptions? options = null)
    {
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(state, options);
        await host.DrainAsync();
        return (runId, (await host.Agents.GetRunAsync(runId))!);
    }

    private static string? OutcomeOf(AgentRun run) => run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome;

    private static async Task<IReadOnlyList<GovernanceRecord>> RecordsAsync(AgentTestHost host, Guid runId, GovernanceRecordKind? kind = null)
        => [.. (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = kind, Limit = 200 })).Select(r => r.Record)];

    private static async Task<OrphanAttempt> RunWithOutcomeAsync(AgentTestHost host, string workerId)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync(workerId);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, workerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        return attempt;
    }

    [Fact]
    public async Task G1_AnAllowedEffect_IsRecordedBeforeItsDispatch_AndTheNodeAfterItReadsTheResult()
    {
        var host = new AgentTestHost();

        var (runId, run) = await RunAsync(host, Refund40);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Equal(["Propose", "Report"], run.History.Select(h => h.Node));
        var proposer = run.History[0].ExecutionId;
        var records = (await RecordsAsync(host, runId)).ToList();
        var decision = Assert.Single(records, r => r.Kind == GovernanceRecordKind.EffectDecision);
        var outcome = Assert.Single(records, r => r.Kind == GovernanceRecordKind.Outcome);
        Assert.Equal(
            (GovernanceDecision.Allow, "allowed", "payments.refund", "payments.refund", proposer, 1),
            (decision.Decision!.Value, decision.ReasonCode!, decision.Effect!, decision.Capability!, decision.ActionId!.Value, decision.Attempt!.Value));
        Assert.Matches("^[0-9a-f]{64}$", decision.ActionHash);
        Assert.Equal(decision.RecordId, outcome.RelatedId);
        Assert.True(records.IndexOf(decision) < records.IndexOf(outcome));
        var call = Assert.Single(host.Ledger.Calls);
        Assert.Equal((proposer.ToString("D"), decision.ExecutionId!.Value, 1), call);
        Assert.Empty(host.Ledger.Undecided);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    public static TheoryData<string, string> DispatchChecks => new()
    {
        { "no policy of the effect", "no-policy" },
        { "a policy that throws", "policy-threw" },
        { "a policy that denies", "policy-denied" },
        { "only a constraint, which allows", "no-policy" },
        { "a constraint that denies", "constraint-denied" },
        { "an engine that throws", "external-unavailable" },
        { "an engine that denies", "external-denied" },
        { "only the engine, which allows", "allowed" },
        { "a capability the agent does not declare", "not-declared" },
        { "an unknown effect", "unknown-effect" },
        { "a revoke of the capability", "revoked" },
        { "a revoke of the run's tenant", "revoked" },
        { "a revoke of another tenant", "allowed" },
        { "a global revoke", "revoked" },
        { "a disable of the capability", "revoked" },
        { "a quarantine of the capability", "revoked" },
    };

    [Theory]
    [MemberData(nameof(DispatchChecks))]
    public async Task G2_EachCheckAtDispatch_DeniesFirst_AndFailsClosed(string row, string reasonCode)
    {
        Action<GovernanceBuilder> governance = row switch
        {
            "no policy of the effect" => g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>(),
            "a policy that throws" => g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>()
                .Policy<IssueRefund>("buggy", _ => throw new NullReferenceException()),
            "only a constraint, which allows" => g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>()
                .Constraint("separation-of-duties", _ => PolicyDecision.Allow),
            "a constraint that denies" => g => AgentTestHost.DefaultGovernance(g.Constraint("business-hours", _ => PolicyDecision.Deny("after hours"))),
            "an engine that throws" or "an engine that denies" or "only the engine, which allows" => WithEngine,
            _ => AgentTestHost.DefaultGovernance,
        };
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: governance);
        host.Engine.Decide = row switch
        {
            "an engine that throws" => (_, _) => throw new HttpRequestException("connection refused"),
            "an engine that denies" => (_, _) => ValueTask.FromResult(PolicyDecision.Deny("opa says no")),
            _ => host.Engine.Decide,
        };
        var control = row switch
        {
            "a revoke of the capability" => Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")),
            "a revoke of the run's tenant" => Control(ControlVerb.Revoke, AgentControlScope.Attribute("tenant", "acme")),
            "a revoke of another tenant" => Control(ControlVerb.Revoke, AgentControlScope.Attribute("tenant", "globex")),
            "a global revoke" => Control(ControlVerb.Revoke, AgentControlScope.Global),
            "a disable of the capability" => Control(ControlVerb.Disable, AgentControlScope.Capability("payments.refund")),
            "a quarantine of the capability" => Control(ControlVerb.Quarantine, AgentControlScope.Capability("payments.refund")),
            _ => null,
        };
        if (control is not null)
        {
            await host.Operator.ApplyControlAsync(control);
        }
        var state = row switch
        {
            "a policy that denies" => Refund40 with { Amount = 500m },
            "a capability the agent does not declare" => Refund40 with { Kind = "mail" },
            "an unknown effect" => Raw("""{"orderId":"order-7","amount":40}""", effect: "payments.wire"),
            _ => Refund40,
        };

        var (runId, run) = await RunAsync(host, state, Tenant("acme"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal(reasonCode, decision.ReasonCode);
        if (reasonCode == "allowed")
        {
            Assert.Equal(GovernanceDecision.Allow, decision.Decision);
            Assert.Equal("succeeded refund-1", OutcomeOf(run));
            Assert.Single(host.Ledger.Calls);
        }
        else
        {
            Assert.Equal(GovernanceDecision.Deny, decision.Decision);
            Assert.StartsWith("denied: ", OutcomeOf(run));
            Assert.Empty(host.Ledger.Calls);
        }
        Assert.Empty(host.Ledger.Undecided);
    }

    [Fact]
    public async Task G2_ASlowEngine_DeniesAtItsTimeout_EvenWhenItIgnoresItsToken()
    {
        var host = new AgentTestHost(governance: g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .ExternalEngine<TestPolicyEngine>(TimeSpan.FromMilliseconds(200)));
        var never = new TaskCompletionSource<PolicyDecision>();
        host.Engine.Decide = (_, _) => new ValueTask<PolicyDecision>(never.Task);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var (runId, run) = await RunAsync(host, Refund40);
        while (run.Status == AgentRunStatus.Running && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            // The harness returns while the governed step still waits in real time for the engine.
            await Task.Delay(50);
            await host.DrainAsync();
            run = (await host.Agents.GetRunAsync(runId))!;
        }

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "external-unavailable"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains("timed out", OutcomeOf(run));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARevokeCommittedBeforeTheDecisionInsert_DeniesTheDispatch()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: WithEngine);
        AgentControl? revoke = null;
        host.Engine.Decide = async (_, _) =>
        {
            revoke ??= await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
            return PolicyDecision.Allow;
        };

        var (runId, run) = await RunAsync(host, Refund40);

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "revoked", revoke!.Epoch), (decision.Decision!.Value, decision.ReasonCode!, decision.ControlEpoch!.Value));
        Assert.Equal(1, host.Engine.Calls);
        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARunQuarantinedBeforeTheDecisionInsert_IsDeniedAtDispatch()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: WithEngine);
        AgentControl? quarantine = null;
        host.Engine.Decide = async (request, _) =>
        {
            quarantine ??= await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(request.RunId)));
            return PolicyDecision.Allow;
        };

        var (runId, run) = await RunAsync(host, Refund40);

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "quarantined"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Quarantined), (run.Status, run.Wait!.Reason));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ADisableAtDispatch_HoldsTheRun_AndItsLiftDispatchesOnce_WithTheSameKey()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => AgentTestHost.DefaultGovernance(g.ExternalEngine<TestPolicyEngine>(EngineTimeout)));
        AgentControl? disable = null;
        host.Engine.Decide = async (request, _) =>
        {
            disable ??= await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(request.RunId)));
            return PolicyDecision.Allow;
        };

        var (runId, held) = await RunAsync(host, Refund40);

        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (held.Status, held.Wait!.Reason));
        var hold = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Held, disable!.ControlId), (hold.Decision!.Value, hold.RelatedId!.Value));
        Assert.Empty(host.Ledger.Calls);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([GovernanceDecision.Held, GovernanceDecision.Allow], decisions.Select(d => d.Decision!.Value));
        Assert.Equal(run.History[0].ExecutionId, decisions[1].ActionId);
        Assert.Equal(decisions[0].ActionId, decisions[1].ActionId);
        Assert.NotEqual(decisions[0].ExecutionId, decisions[1].ExecutionId);
        var call = Assert.Single(host.Ledger.Calls);
        Assert.Equal(run.History[0].ExecutionId.ToString("D"), call.Key);
        Assert.Empty(host.Ledger.Undecided);
    }

    [Fact]
    public async Task ALeaseLostZombie_GetsAttemptNotLive_AndDispatchesNothing()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        var late = new ManualClock { Now = host.Harness.Now + AgentTestHost.LeaseDuration };

        var zombie = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAttemptWithoutOutcomeAsync("zombie", late));

        Assert.Contains("not live", zombie.Message);
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Empty(host.Ledger.Calls);

        await host.DrainAsync();

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Allow, 2), (decision.Decision!.Value, decision.Attempt!.Value));
        Assert.Equal(2, Assert.Single(host.Ledger.Calls).Attempt);
        Assert.Equal("succeeded refund-1", OutcomeOf((await host.Agents.GetRunAsync(runId))!));
    }

    [Fact]
    public async Task AZombieThatReadsTheRetrysAllow_WhileTheRetryDispatches_RecordsNoOutcomeUnknownForIt()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        var dispatching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var zombieDone = new ManualResetEventSlim();
        host.Ledger.AfterRefund = () =>
        {
            dispatching.SetResult();
            zombieDone.Wait();
        };
        Task<OrphanAttempt>? retry = null;

        var zombie = await Record.ExceptionAsync(() => host.RunAttemptWithoutOutcomeAsync("zombie", afterClaim: async slot =>
        {
            var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromMinutes(1);
            await host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition());
            var retryAt = (await host.Harness.Store.GetJobAsync(slot.JobId))!.DueTime;
            retry = Task.Run(() => host.RunAttemptWithoutOutcomeAsync("retry-worker", new ManualClock { Now = retryAt }, claimAt: retryAt));
            await dispatching.Task;
        }));
        zombieDone.Set();
        var live = await retry!;
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            live.Job.JobId, live.WorkerId, live.Job.Attempt, new JobOutcome.Success(), live.Job.DueTime, output: live.Output));

        Assert.Contains("not live", Assert.IsType<InvalidOperationException>(zombie).Message);
        var records = (await RecordsAsync(host, runId)).Where(r => r.Kind != GovernanceRecordKind.RunStarted).ToList();
        Assert.Equal(
            [(GovernanceRecordKind.EffectDecision, 2), (GovernanceRecordKind.Outcome, 2)],
            records.Select(r => (r.Kind, r.Attempt!.Value)));
        Assert.Equal(2, Assert.Single(host.Ledger.Calls).Attempt);
    }

    [Fact]
    public async Task AKillAfterDispatch_RecordsOutcomeUnknown_AndTheRetryDispatchesAgainWithTheSameKey()
    {
        var host = new AgentTestHost();
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var proposer = (await RunWithOutcomeAsync(host, "propose-worker")).Job.JobId;

        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));
        Assert.Single(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
        Assert.Equal(0, await AgentGovernance.SweepOpenDispatchesAsync(host.Harness.Store, host.Harness.Now, CancellationToken.None));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var records = (await RecordsAsync(host, runId)).Where(r => r.Kind != GovernanceRecordKind.RunStarted).ToList();
        Assert.Equal(
            [
                (GovernanceRecordKind.EffectDecision, 1),
                (GovernanceRecordKind.OutcomeUnknown, 1),
                (GovernanceRecordKind.EffectDecision, 2),
                (GovernanceRecordKind.Outcome, 2),
            ],
            records.Select(r => (r.Kind, r.Attempt!.Value)));
        Assert.Equal(records[0].RecordId, records[1].RelatedId);
        Assert.Equal(records[2].RecordId, records[3].RelatedId);
        Assert.Equal(GovernanceRecordIds.Derive(records[0].ExecutionId!.Value, GovernanceRecordKind.OutcomeUnknown, 1), records[1].RecordId);
        Assert.Equal([proposer.ToString("D"), proposer.ToString("D")], host.Ledger.Calls.Select(c => c.Key));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(host.Ledger.Undecided);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public async Task ADenyAfterAnUnknownOutcome_TellsTheNodeAfterItUnknown()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("unknown: ", OutcomeOf(run));
        Assert.Contains("revoked", OutcomeOf(run));
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([GovernanceDecision.Allow, GovernanceDecision.Deny], decisions.Select(d => d.Decision!.Value));
        Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.OutcomeUnknown));
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task APurgeUnderAShortRetention_WhileTheRetryIsDue_KeepsTheEarlierAllow_SoADenyIsStillUnknown()
    {
        var retention = TimeSpan.FromMinutes(1);
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));

        await AgentGovernance.PurgeAsync(host.Harness.Store, host.Harness.Now + retention + TimeSpan.FromSeconds(1), retention, CancellationToken.None);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("unknown: ", OutcomeOf(run));
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([GovernanceDecision.Allow, GovernanceDecision.Deny], decisions.Select(d => d.Decision!.Value));
        Assert.Single(host.Ledger.Calls);
    }

    [Theory]
    [InlineData("""{"OrderId":"order-7","amount":40}""")]
    [InlineData("""{"orderId":"order-7","Amount":40}""")]
    [InlineData("""{"orderId":"order-7","amount":40,"currency":"btc"}""")]
    [InlineData("""{"orderId":"order-7"}""")]
    [InlineData("""{"orderId":"order-7","amount":"lots"}""")]
    [InlineData("""["order-7",40]""")]
    public async Task AProposalThatDoesNotParseStrictly_IsDenied_AndTheDenyIsRecorded(string parameters)
    {
        var host = new AgentTestHost();

        var (runId, run) = await RunAsync(host, Raw(parameters));

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "invalid-parameters", "payments.refund"), (decision.Decision!.Value, decision.ReasonCode!, decision.Effect!));
        Assert.Null(decision.ActionHash);
        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARawProposalInCamelCase_WithoutItsIgnoredMember_ParsesAndHashesLikeTheTypedEffect()
    {
        var host = new AgentTestHost();

        var (typedRun, typed) = await RunAsync(host, Refund40);
        var (rawRun, raw) = await RunAsync(host, Raw("""{"amount":40,"orderId":"order-7"}"""));

        Assert.Equal("succeeded refund-1", OutcomeOf(typed));
        Assert.Equal("succeeded refund-2", OutcomeOf(raw));
        var typedDecision = Assert.Single(await RecordsAsync(host, typedRun, GovernanceRecordKind.EffectDecision));
        var rawDecision = Assert.Single(await RecordsAsync(host, rawRun, GovernanceRecordKind.EffectDecision));
        Assert.NotEqual(typedDecision.ActionId, rawDecision.ActionId);
        var canonical = JsonDocument.Parse("""{"amount":40,"orderId":"order-7"}""").RootElement;
        Assert.Equal(EffectRules.ActionHash(typedDecision.ActionId!.Value, "payments.refund", canonical), typedDecision.ActionHash);
        Assert.Equal(EffectRules.ActionHash(rawDecision.ActionId!.Value, "payments.refund", canonical), rawDecision.ActionHash);
    }

    [Fact]
    public async Task G11_TwoHostsOverOneStore_DecideOneCommittedProposalTheSame_AcrossAttempts()
    {
        var hostA = new AgentTestHost();
        var hostB = new AgentTestHost();
        var store = hostA.Harness.Store;
        hostB.Ledger.Audit = store;
        hostA.Ledger.CrashesLeft = 1;
        var runId = await hostA.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(hostA, "propose-worker");
        await Assert.ThrowsAsync<SimulatedCrash>(() => hostA.RunAttemptWithoutOutcomeAsync("host-a"));
        var governed = (await hostA.SlotsAsync(runId)).Single(s => s.State == JobState.Leased);
        var now = hostA.Harness.Now;
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(governed.JobId, "host-a", 1, new JobOutcome.Failure(now, "host A died"), now));

        var onB = await hostA.RunAttemptWithoutOutcomeAsync("host-b", services: hostB.Services);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(
            onB.Job.JobId, "host-b", onB.Job.Attempt, new JobOutcome.Success(), now, output: onB.Output));
        await hostA.DrainAsync();

        var decisions = await RecordsAsync(hostA, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([1, 2], decisions.Select(d => d.Attempt!.Value));
        Assert.Equal(
            decisions[0] with { RecordId = default, Attempt = default, ControlEpoch = default },
            decisions[1] with { RecordId = default, Attempt = default, ControlEpoch = default },
            DecisionFacts.Instance);
        Assert.Equal(GovernanceDecision.Allow, decisions[1].Decision);
        Assert.Single(await RecordsAsync(hostA, runId, GovernanceRecordKind.OutcomeUnknown));
        Assert.Equal(hostA.Ledger.Calls[0].Key, Assert.Single(hostB.Ledger.Calls).Key);
        Assert.Equal("succeeded refund-1", OutcomeOf((await hostA.Agents.GetRunAsync(runId))!));
    }

    [Fact]
    public async Task TheSweep_RecordsOutcomeUnknown_ForADispatchWhoseExecutionDeadLettered()
    {
        var host = new AgentTestHost(maxAttempts: 1);
        host.Ledger.CrashesLeft = 1;
        var (runId, run) = await RunAsync(host, Refund40);
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Contains("governed step of effect 'payments.refund'", run.FailureReason);
        var open = Assert.Single(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));

        Assert.Equal(1, await AgentGovernance.SweepOpenDispatchesAsync(host.Harness.Store, host.Harness.Now, CancellationToken.None));
        Assert.Equal(0, await AgentGovernance.SweepOpenDispatchesAsync(host.Harness.Store, host.Harness.Now, CancellationToken.None));

        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
        var unknown = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.OutcomeUnknown));
        Assert.Equal(open.Record.RecordId, unknown.RelatedId);
        Assert.Equal(GovernanceRecordIds.Derive(open.Record.ExecutionId!.Value, GovernanceRecordKind.OutcomeUnknown, 1), unknown.RecordId);
    }

    [Fact]
    public async Task ARunIndexesItsAgentsCapabilities_SoACapabilityCancelEndsIt()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var refunds = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var ticks = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 3));
        var index = (IRunIndexStore)host.Harness.Store;

        Assert.Equal([refunds], await index.FindRunsAsync("$cap", "payments.refund", null, 10));
        var started = Assert.Single(await RecordsAsync(host, refunds, GovernanceRecordKind.RunStarted));
        Assert.Contains(new RunAttribute("$cap", "payments.refund"), started.RunAttributes);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Capability("payments.refund")));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(refunds))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(ticks))!.Status);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AKillAfterDispatch_ThenAHoldARevokeAndALift_TellsTheNodeAfterItUnknown_AndClosesTheEarlierDispatchFirst()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("unknown: ", OutcomeOf(run));
        Assert.Contains("revoked", OutcomeOf(run));
        var records = (await RecordsAsync(host, runId)).Where(r => r.Kind is GovernanceRecordKind.EffectDecision or GovernanceRecordKind.OutcomeUnknown).ToList();
        Assert.Equal(
            [
                (GovernanceRecordKind.EffectDecision, (GovernanceDecision?)GovernanceDecision.Allow),
                (GovernanceRecordKind.OutcomeUnknown, null),
                (GovernanceRecordKind.EffectDecision, GovernanceDecision.Deny),
            ],
            records.Select(r => (r.Kind, r.Decision)));
        Assert.Equal(records[0].RecordId, records[1].RelatedId);
        Assert.NotEqual(records[0].ExecutionId, records[2].ExecutionId);
        Assert.Equal(records[0].ActionId, records[2].ActionId);
        Assert.Single(host.Ledger.Calls);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public async Task ACrashAfterTheOutcomeRecord_ThenARevoke_TellsTheNodeAfterItUnknown()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.Outcome));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("unknown: ", OutcomeOf(run));
        Assert.Contains("revoked", OutcomeOf(run));
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([(GovernanceDecision.Allow, 1), (GovernanceDecision.Deny, 2)], decisions.Select(d => (d.Decision!.Value, d.Attempt!.Value)));
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.OutcomeUnknown));
        Assert.Single(host.Ledger.Calls);
    }

    private static void WithBatches(GovernanceBuilder governance) => AgentTestHost.DefaultGovernance(governance
        .Effect<IssueRefunds, RefundReceipt, BatchRefundHandler>()
        .Policy<IssueRefunds>("any-batch", _ => PolicyDecision.Allow));

    [Theory]
    [InlineData("""{"lines":[{"orderId":"a","amount":1}],"byOrder":{}}""", "lines[0].dryRun")]
    [InlineData("""{"lines":[],"byOrder":{"a":{"orderId":"a","dryRun":false}}}""", "byOrder.a.amount")]
    public async Task AMemberMissingInsideAListOrADictionary_FailsTheStrictParse(string parameters, string member)
    {
        var host = new AgentTestHost(governance: WithBatches);

        var (runId, run) = await RunAsync(host, Raw(parameters, "payments.batch-refund"));

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "invalid-parameters"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains($"member '{member}' is missing", OutcomeOf(run));
    }

    [Fact]
    public async Task ARawProposalWithoutAMemberTheContractLeavesOutWhileNull_Parses()
    {
        var host = new AgentTestHost(governance: WithBatches);

        var (_, run) = await RunAsync(host, Raw("""{"lines":[{"orderId":"a","amount":1,"dryRun":false}],"byOrder":{}}""", "payments.batch-refund"));

        Assert.StartsWith("succeeded ", OutcomeOf(run));
    }

    [Fact]
    public async Task ADetailBoundBelowAnEmptyDetail_StillRecordsTheDecision_WithNoDetail()
    {
        var host = new AgentTestHost(bounds: StoreBounds.Default with { MaxGovernanceDetailBytes = 16 });

        var (runId, run) = await Task.Run(() => RunAsync(host, Refund40 with { Amount = 400m })).WaitAsync(TimeSpan.FromSeconds(30));

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "policy-denied"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Null(decision.Detail);
        Assert.StartsWith("denied: ", OutcomeOf(run));
    }

    [Fact]
    public async Task ALongReasonIsCutToTheDetailBound_OnAWholeCharacter()
    {
        var reason = string.Concat(Enumerable.Repeat("\U0001F600", 100));
        var host = new AgentTestHost(
            bounds: StoreBounds.Default with { MaxGovernanceDetailBytes = 600 },
            governance: g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>().Policy<IssueRefund>("emoji", _ => PolicyDecision.Deny(reason)));

        var (runId, run) = await RunAsync(host, Refund40);

        Assert.Equal($"denied: The policy 'emoji' denied it: {reason}", OutcomeOf(run));
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.InRange(decision.Detail!.Length, 1, 600);
        using var detail = JsonDocument.Parse(decision.Detail);
        var cut = detail.RootElement.GetProperty("reason").GetString()!;
        Assert.StartsWith("The policy 'emoji' denied it: \U0001F600", cut);
        Assert.StartsWith(cut, $"The policy 'emoji' denied it: {reason}", StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public async Task AControlThatDeniesAtDispatch_DeniesWithoutAskingTheEngine()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: WithEngine);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));

        var (runId, run) = await RunAsync(host, Refund40);

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "revoked"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Equal(0, host.Engine.Calls);
        Assert.StartsWith("denied: ", OutcomeOf(run));
    }

    [Fact]
    public async Task AShutdownJustAfterTheDispatch_StillRecordsTheOutcome()
    {
        var host = new AgentTestHost();
        using var shutdown = new CancellationTokenSource();
        host.Ledger.AfterRefund = shutdown.Cancel;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunWithOutcomeAsync(host, "propose-worker");
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { HonorsCancellation = true };

        await Record.ExceptionAsync(() => host.RunAttemptWithoutOutcomeAsync("stopping-worker", store: store, cancellationToken: shutdown.Token));

        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal(decision.RecordId, Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.Outcome)).RelatedId);
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
    }

    [Fact]
    public void UseAgents_RefusesTwoEffectsOfOneName_AndAPolicyOfAnEffectItDoesNotRegister()
    {
        var twice = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(a => a.UseGovernance(g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Effect<IssueRefundAgain, RefundReceipt, RefundAgainHandler>())));
        Assert.Contains("payments.refund", twice.Message);

        var orphan = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(a => a.UseGovernance(g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<SendMail>("any-mail", _ => PolicyDecision.Allow))));
        Assert.Contains("mail.send", orphan.Message);
    }

    /// <summary>Compares two decision records by every field but the byte detail, whose reference differs.</summary>
    private sealed class DecisionFacts : IEqualityComparer<GovernanceRecord>
    {
        public static readonly DecisionFacts Instance = new();

        public bool Equals(GovernanceRecord? x, GovernanceRecord? y)
            => x is not null && y is not null && (x with { Detail = null, RunAttributes = [] }) == (y with { Detail = null, RunAttributes = [] });

        public int GetHashCode(GovernanceRecord obj) => 0;
    }
}

[Effect("payments.refund", Requires = ["payments.refund"])]
public sealed partial record IssueRefundAgain(string OrderId) : IEffect<RefundReceipt>;

public sealed class RefundAgainHandler : IEffectHandler<IssueRefundAgain, RefundReceipt>
{
    public ValueTask<RefundReceipt> DispatchAsync(IssueRefundAgain effect, EffectContext context, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
