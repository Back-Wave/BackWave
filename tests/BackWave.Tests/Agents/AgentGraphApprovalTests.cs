using System.Text.Json;
using BackWave.Jobs;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphApprovalTests
{
    private const string SupportPolicy = "RequireApproval<IssueRefund> of graph customer-support version 2";

    private static SupportCase Case(decimal amount, bool transfer = false) => new("order-7", amount, [], transfer);

    private static async Task<AgentRun> RunAsync(ApprovalHost host, Guid runId) => (await host.Agents.GetRunAsync(runId))!;

    private static async Task<IReadOnlyList<GovernanceRecord>> DecisionsAsync(ApprovalHost host, Guid runId)
        => [.. (await host.Harness.Store.ListGovernanceRecordsAsync(
            new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision, Limit = 10 })).Select(r => r.Record)];

    private static (string Reason, string Trace) DetailOf(GovernanceRecord decision)
    {
        using var detail = JsonDocument.Parse(decision.Detail);
        return (detail.RootElement.GetProperty("reason").GetString()!,
            string.Join('\n', detail.RootElement.GetProperty("trace").EnumerateArray().Select(line => line.GetString())));
    }

    private static SupportCase CaseOf(AgentRun run) => run.State.Deserialize(GraphApprovalTestJson.Default.SupportCase)!;

    [Fact]
    public async Task ARefundOf20_FromTheGraph_IsAllowedByItsApprovalPolicy_AndDispatched()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<CustomerSupportGraph>(Case(20m));

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["read", "fold", "resolve"], CaseOf(run).Trail);
        Assert.Equal("succeeded", CaseOf(run).Outcome);
        var decision = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.Allow, "allowed"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains($"policy {SupportPolicy}: allow", DetailOf(decision).Trace, StringComparison.Ordinal);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf120_FromTheGraph_WaitsForAnApproval_AndDispatchesOnceAfterApproveAsync()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<CustomerSupportGraph>(Case(120m));

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        Assert.Equal(("payments.refund", 120m), (waiting.Wait!.Approval!.Effect, waiting.Wait.Approval.Parameters.GetProperty("amount").GetDecimal()));
        var asked = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.RequireApproval, "approval-required"), (asked.Decision!.Value, asked.ReasonCode!));
        Assert.Equal($"The policy '{SupportPolicy}' requires an approval: a refund over 50.00 needs a person", DetailOf(asked).Reason);
        Assert.Empty(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, waiting.Wait.Approval.ActionHash, "bob"));
        await host.DrainAsync();
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, waiting.Wait.Approval.ActionHash, "bob"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("succeeded", CaseOf(run).Outcome);
        Assert.Single(host.Ledger.Calls);
        var allowed = (await DecisionsAsync(host, runId)).Single(d => d.Decision == GovernanceDecision.Allow);
        Assert.Contains($"policy '{SupportPolicy}': the approval of bob meets it", DetailOf(allowed).Trace, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATransfer_FromTheGraph_IsDeniedNotDeclared()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<CustomerSupportGraph>(Case(20m, transfer: true));

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied: ", CaseOf(run).Outcome, StringComparison.Ordinal);
        var decision = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.Deny, "not-declared", "payments.transfer"), (decision.Decision!.Value, decision.ReasonCode!, decision.Capability!));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf500_FromAnotherAgent_IsDecidedByThatAgentsOwnPolicy_AndItsTraceDoesNotNameTheGraphsPolicy()
    {
        var host = new ApprovalHost(refunder: o => o.Policy<IssueRefund>(
            "refunder-limit", r => r.Effect.Amount <= 100m ? PolicyDecision.Allow : PolicyDecision.Deny("over 100")));
        var runId = await host.StartAsync<RefundAgent, RefundState>(new RefundState("order-9", 500m));

        var decision = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.Deny, "policy-denied"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains("refunder-limit", DetailOf(decision).Trace, StringComparison.Ordinal);
        Assert.DoesNotContain("customer-support", DetailOf(decision).Trace, StringComparison.Ordinal);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf500_FromAnotherAgentWithNoPolicy_IsDeniedNoPolicy_BecauseTheGraphsAllowCoversOnlyTheGraph()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<RefundAgent, RefundState>(new RefundState("order-9", 500m));

        var decision = Assert.Single(await DecisionsAsync(host, runId));
        Assert.Equal((GovernanceDecision.Deny, "no-policy"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.DoesNotContain("customer-support", DetailOf(decision).Trace, StringComparison.Ordinal);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundFromAnIncludedClassesNode_IsDecidedByTheGraphsApprovalPolicy_UnderTheCapabilityTheClassDeclares()
    {
        const string policy = "RequireApproval<IssueRefund> of graph included-refund-desk version 1";
        var host = new ApprovalHost();
        var small = await host.StartAsync<IncludedRefundApprovalGraph, RefundState>(new RefundState("order-3", 20m));
        var large = await host.StartAsync<IncludedRefundApprovalGraph, RefundState>(new RefundState("order-4", 120m));

        Assert.Equal(["payments.refund"], IncludedRefundApprovalGraph.Definition.Capabilities);
        var allowed = Assert.Single(await DecisionsAsync(host, small));
        Assert.Equal((GovernanceDecision.Allow, "allowed"), (allowed.Decision!.Value, allowed.ReasonCode!));
        Assert.Contains($"policy {policy}: allow", DetailOf(allowed).Trace, StringComparison.Ordinal);
        var waiting = await RunAsync(host, large);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        Assert.Equal($"The policy '{policy}' requires an approval: a refund over 50.00 needs a person", DetailOf(Assert.Single(await DecisionsAsync(host, large))).Reason);
        Assert.Single(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(large, waiting.Wait!.Approval!.ActionHash, "bob"));
        await host.DrainAsync();

        foreach (var id in new[] { small, large })
        {
            var run = await RunAsync(host, id);
            Assert.Equal(AgentRunStatus.Completed, run.Status);
            Assert.Equal(["refund/Propose", "refund/Report", "wrap-up"], run.History.Select(h => h.Node));
            Assert.StartsWith("succeeded ", run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome, StringComparison.Ordinal);
        }
        Assert.Equal(2, host.Ledger.Calls.Count);
    }

    [Fact]
    public async Task ARefundOf120_FromAFragmentsPropose_WaitsForTheGraphsApproval_AndDispatchesAfterApproveAsync()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<FragmentRefundApprovalGraph>(Case(120m));

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        Assert.Equal(
            "The policy 'RequireApproval<IssueRefund> of graph fragment-support version 1' requires an approval: a refund over 50.00 needs a person",
            DetailOf(Assert.Single(await DecisionsAsync(host, runId))).Reason);
        Assert.Empty(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, waiting.Wait!.Approval!.ActionHash, "bob"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["read", "fold", "resolve"], CaseOf(run).Trail);
        Assert.Equal("succeeded", CaseOf(run).Outcome);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf120_InEachPassOfALoop_WaitsForItsOwnApproval_AndDispatchesOncePerPass()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<LoopedRefundApprovalGraph>(Case(120m));

        var hashes = new List<string>();
        for (var pass = 1; pass <= 2; pass++)
        {
            var waiting = await RunAsync(host, runId);
            Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
            Assert.Equal(pass - 1, host.Ledger.Calls.Count);
            hashes.Add(waiting.Wait!.Approval!.ActionHash);
            Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, waiting.Wait.Approval.ActionHash, "bob"));
            await host.DrainAsync();
        }

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["fold", "fold", "resolve"], CaseOf(run).Trail);
        Assert.Equal(2, host.Ledger.Calls.Count);
        Assert.Equal(2, hashes.Distinct().Count());
        Assert.Equal(
            [GovernanceDecision.RequireApproval, GovernanceDecision.Allow, GovernanceDecision.RequireApproval, GovernanceDecision.Allow],
            (await DecisionsAsync(host, runId)).Select(d => d.Decision!.Value));
    }

    [Fact]
    public async Task ARefundOf20_InEachPassOfALoop_IsAllowedWithNoApproval()
    {
        var host = new ApprovalHost();
        var runId = await host.StartAsync<LoopedRefundApprovalGraph>(Case(20m));

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["fold", "fold", "resolve"], CaseOf(run).Trail);
        Assert.Equal(2, host.Ledger.Calls.Count);
        Assert.All(await DecisionsAsync(host, runId), d => Assert.Equal(GovernanceDecision.Allow, d.Decision!.Value));
    }

    [Fact]
    public async Task APredicateThatThrows_DeniesTheEffectPolicyThrew_ForItsGraphOnly()
    {
        var host = new ApprovalHost();
        var brittle = await host.StartAsync<BrittleSupportGraph>(Case(20m));
        var support = await host.StartAsync<CustomerSupportGraph>(Case(20m));

        var denied = Assert.Single(await DecisionsAsync(host, brittle));
        Assert.Equal((GovernanceDecision.Deny, "policy-threw"), (denied.Decision!.Value, denied.ReasonCode!));
        Assert.Equal("The policy 'RequireApproval<IssueRefund> of graph brittle-support version 1' threw InvalidOperationException.", DetailOf(denied).Reason);
        Assert.StartsWith("denied: ", CaseOf(await RunAsync(host, brittle)).Outcome, StringComparison.Ordinal);
        Assert.Equal("allowed", Assert.Single(await DecisionsAsync(host, support)).ReasonCode);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task RequireApproval_AndAnAgentOptionsPolicyOfTheSameEffect_BothDecide_AndADenyWins()
    {
        var host = new ApprovalHost(support: o => o.Policy<IssueRefund>(
            "support-cap", r => r.Effect.Amount <= 100m ? PolicyDecision.Allow : PolicyDecision.Deny("a refund over 100.00 is not ours to give")));
        var small = await host.StartAsync<CustomerSupportGraph>(Case(20m));
        var large = await host.StartAsync<CustomerSupportGraph>(Case(500m));

        var allowed = Assert.Single(await DecisionsAsync(host, small));
        Assert.Equal("allowed", allowed.ReasonCode);
        Assert.Contains($"policy {SupportPolicy}: allow", DetailOf(allowed).Trace, StringComparison.Ordinal);
        Assert.Contains("policy support-cap: allow", DetailOf(allowed).Trace, StringComparison.Ordinal);
        var denied = Assert.Single(await DecisionsAsync(host, large));
        Assert.Equal((GovernanceDecision.Deny, "policy-denied"), (denied.Decision!.Value, denied.ReasonCode!));
        Assert.Equal("The policy 'support-cap' denied it: a refund over 100.00 is not ours to give", DetailOf(denied).Reason);
        Assert.Contains($"ask approval: The policy '{SupportPolicy}' requires an approval", DetailOf(denied).Trace, StringComparison.Ordinal);
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, large)).Status);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public void RequireApprovalOfAnUnregisteredEffect_FailsUseAgents_WithTheReasonOfAnUnscopedPolicy()
    {
        const string name = "RequireApproval<IssueRefunds> of graph batch-support version 1";
        static void RefundsOnly(GovernanceBuilder g) => g.Effect<IssueRefund, RefundReceipt, RefundHandler>();

        var scoped = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(agents => agents
            .Add<BatchApprovalGraph>(o => o.Json(GraphApprovalTestJson.Default))
            .UseGovernance(RefundsOnly)));
        var unscoped = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(agents => agents
            .Add<CustomerSupportGraph>(o => o.Json(GraphApprovalTestJson.Default))
            .UseGovernance(g =>
            {
                RefundsOnly(g);
                g.Policy<IssueRefunds>(name, _ => PolicyDecision.Allow);
            })));

        Assert.Equal(unscoped.Message, scoped.Message);
        Assert.Equal(
            $"Policy '{name}' decides effect 'payments.batch-refund', which is not registered. Register it with Effect<TEffect, TResult, THandler>().",
            scoped.Message);
    }

    [Fact]
    public void Build_RefusesTwoApprovalsOfOneEffect_AndAnApprovalWithNoReason()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportCase>
            .Create("double-check")
            .RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "over 50.00")
            .RequireApproval<IssueRefund>(refund => refund.OrderId.StartsWith("vip-", StringComparison.Ordinal), reason: "a VIP order")
            .RequireApproval<TransferFunds>(_ => true, reason: " ")
            .Then<ReadCustomerNode>()
            .Build());

        Assert.Equal(
        [
            "RequireApproval<IssueRefund> is called 2 times. A graph asks once per effect, because the decision trace names its policy " +
                "'RequireApproval<IssueRefund> of graph double-check version 1'. Join the predicates into one call with ||.",
            "RequireApproval<TransferFunds> has no reason. Pass the reason the decision record shows, such as reason: \"a refund over 50.00 needs a person\".",
        ], refused.Problems);
    }

    [Fact]
    public void RequireApproval_RefusesANullPredicate_OrANullReason()
    {
        var graph = AgentGraph<SupportCase>.Create("nulls");

        Assert.Throws<ArgumentNullException>(() => graph.RequireApproval<IssueRefund>(null!, "over 50.00"));
        Assert.Throws<ArgumentNullException>(() => graph.RequireApproval<IssueRefund>(_ => true, null!));
    }

    private sealed class ApprovalHost
    {
        public ApprovalHost(Action<AgentOptions>? support = null, Action<AgentOptions>? refunder = null)
        {
            var services = new ServiceCollection().AddSingleton<NodeLog>().AddSingleton<EffectLedger>();
            services.UseAgents(agents => agents
                .Add<CustomerSupportGraph>(o => (support ?? (_ => { }))(o.Json(GraphApprovalTestJson.Default)))
                .Add<BrittleSupportGraph>(o => o.Json(GraphApprovalTestJson.Default))
                .Add<IncludedRefundApprovalGraph>(o => o.Json(AgentTestJson.Default))
                .Add<FragmentRefundApprovalGraph>(o => o.Json(GraphApprovalTestJson.Default))
                .Add<LoopedRefundApprovalGraph>(o => o.Json(GraphApprovalTestJson.Default))
                .Add<RefundAgent>(o => (refunder ?? (_ => { }))(o.Json(AgentTestJson.Default)))
                .UseGovernance(g => g
                    .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                    .Effect<TransferFunds, TransferReceipt, TransferHandler>()));
            var provider = services.BuildServiceProvider();
            Harness = new BackWaveHarness(new JobRegistry(provider.GetServices<JobRegistration>()), provider);
            Agents = Harness.Client.Agents(provider);
            Ledger = provider.GetRequiredService<EffectLedger>();
            Ledger.Audit = Harness.Store;
        }

        public BackWaveHarness Harness { get; }

        public IAgentClient Agents { get; }

        public EffectLedger Ledger { get; }

        public Task DrainAsync() => Harness.AdvanceAsync(TimeSpan.FromHours(1));

        public Task<Guid> StartAsync<TGraph>(SupportCase state)
            where TGraph : class, IAgent<SupportCase>
            => StartAsync<TGraph, SupportCase>(state);

        public async Task<Guid> StartAsync<TAgent, TState>(TState state)
            where TAgent : class, IAgent<TState>
        {
            var runId = await Agents.StartAsync<TAgent, TState>(state);
            await DrainAsync();
            return runId;
        }
    }
}
