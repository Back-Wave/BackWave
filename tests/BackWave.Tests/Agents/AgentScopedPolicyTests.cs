using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentScopedPolicyTests
{
    private static readonly PolicyDecision OverFifty = PolicyDecision.RequireApproval("a refund over 50.00 needs a person");

    private static void EffectsOnly(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Effect<SendMail, MailReceipt, MailHandler>();

    private static Action<Type, AgentOptions> Scoped<TAgent>(string name, Func<EffectRequest<IssueRefund>, PolicyDecision> policy)
        => (type, options) =>
        {
            if (type == typeof(TAgent))
            {
                options.Policy(name, policy);
            }
        };

    private static Action<Type, AgentOptions> RefundLimit => Scoped<RefundAgent>("refund-limit", r => r.Effect.Amount <= 50m ? PolicyDecision.Allow : OverFifty);

    private static async Task<AgentRun> RefunderAsync(AgentTestHost host, RefundState state)
    {
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(state);
        await host.DrainAsync();
        return (await host.Agents.GetRunAsync(runId))!;
    }

    private static async Task<AgentRun> WardAsync(AgentTestHost host, decimal amount)
    {
        var runId = await host.Agents.StartAsync<WardAgent, WardState>(new WardState("refund", Amount: amount));
        await host.DrainAsync();
        return (await host.Agents.GetRunAsync(runId))!;
    }

    private static async Task<GovernanceRecord> DecisionAsync(AgentTestHost host, Guid runId)
        => Assert.Single(await host.Harness.Store.ListGovernanceRecordsAsync(
            new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision, Limit = 10 })).Record;

    private static string TraceOf(GovernanceRecord decision)
    {
        using var detail = JsonDocument.Parse(decision.Detail);
        return string.Join('\n', detail.RootElement.GetProperty("trace").EnumerateArray().Select(line => line.GetString()));
    }

    [Fact]
    public async Task ARefundOfFifty_OrLess_FromTheScopedAgent_IsAllowedByItsPolicy_AndDispatched()
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: RefundLimit);

        var run = await RefunderAsync(host, new RefundState("order-7", 20m));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var decision = await DecisionAsync(host, run.RunId);
        Assert.Equal((GovernanceDecision.Allow, "allowed"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains("policy refund-limit: allow", TraceOf(decision), StringComparison.Ordinal);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOverFifty_FromTheScopedAgent_WaitsForAnApproval()
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: RefundLimit);

        var run = await RefunderAsync(host, new RefundState("order-7", 120m));

        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (run.Status, run.Wait?.Reason));
        Assert.Equal("payments.refund", run.Wait!.Approval!.Effect);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AnEffectTheScopedAgentDoesNotDeclare_IsDeniedNotDeclared()
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: RefundLimit);

        var run = await RefunderAsync(host, new RefundState("order-7", 20m, Kind: "mail"));

        var decision = await DecisionAsync(host, run.RunId);
        Assert.Equal((GovernanceDecision.Deny, "not-declared"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf500_FromAnotherAgentWithNoPolicy_IsDeniedNoPolicy_BecauseTheScopedPolicyAbstains()
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: Scoped<RefundAgent>("refund-limit", _ => PolicyDecision.Allow));

        var run = await WardAsync(host, 500m);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var decision = await DecisionAsync(host, run.RunId);
        Assert.Equal((GovernanceDecision.Deny, "no-policy"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.DoesNotContain("refund-limit", TraceOf(decision), StringComparison.Ordinal);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARefundOf500_FromAnotherAgent_IsDecidedByThatAgentsOwnPolicy()
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: (type, options) =>
        {
            RefundLimit(type, options);
            Scoped<WardAgent>("ward-limit", r => r.Effect.Amount <= 100m ? PolicyDecision.Allow : PolicyDecision.Deny("over 100"))(type, options);
        });

        var run = await WardAsync(host, 500m);

        var decision = await DecisionAsync(host, run.RunId);
        Assert.Equal((GovernanceDecision.Deny, "policy-denied"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Contains("ward-limit", TraceOf(decision), StringComparison.Ordinal);
        Assert.DoesNotContain("refund-limit", TraceOf(decision), StringComparison.Ordinal);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AScopedPolicyThatThrows_DeniesOnlyItsAgent()
    {
        var host = new AgentTestHost(
            governance: g => EffectsOnly(g.Policy<IssueRefund>("any-refund", _ => PolicyDecision.Allow)),
            agentOptions: Scoped<RefundAgent>("buggy", _ => throw new NullReferenceException()));

        var refunder = await RefunderAsync(host, new RefundState("order-7", 20m));
        var ward = await WardAsync(host, 20m);

        Assert.Equal("policy-threw", (await DecisionAsync(host, refunder.RunId)).ReasonCode);
        Assert.Equal("allowed", (await DecisionAsync(host, ward.RunId)).ReasonCode);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task AScopedAndAnUnscopedPolicyOfOneEffect_BothDecideTheScopedAgent_AndADenyWins()
    {
        var host = new AgentTestHost(
            governance: g => EffectsOnly(g.Policy<IssueRefund>("any-refund", _ => PolicyDecision.Allow)),
            agentOptions: Scoped<RefundAgent>("refund-limit", r => r.Effect.Amount <= 50m ? PolicyDecision.Allow : PolicyDecision.Deny("over 50")));

        var small = await RefunderAsync(host, new RefundState("order-7", 20m));
        var large = await RefunderAsync(host, new RefundState("order-8", 500m));
        var other = await WardAsync(host, 500m);

        var allowed = await DecisionAsync(host, small.RunId);
        Assert.Equal("allowed", allowed.ReasonCode);
        Assert.Contains("policy any-refund: allow", TraceOf(allowed), StringComparison.Ordinal);
        Assert.Contains("policy refund-limit: allow", TraceOf(allowed), StringComparison.Ordinal);
        var denied = await DecisionAsync(host, large.RunId);
        Assert.Equal((GovernanceDecision.Deny, "policy-denied"), (denied.Decision!.Value, denied.ReasonCode!));
        Assert.Contains("The policy 'refund-limit' denied it", TraceOf(denied), StringComparison.Ordinal);
        Assert.Equal("allowed", (await DecisionAsync(host, other.RunId)).ReasonCode);
        Assert.Equal(2, host.Ledger.Calls.Count);
    }

    [Theory]
    [InlineData(false, "no-policy")]
    [InlineData(true, "allowed")]
    public async Task AChildRunOfTheScopedAgent_IsDecidedByItsOwnPolicies_NotItsParents(bool wardHasAPolicy, string reasonCode)
    {
        var host = new AgentTestHost(governance: EffectsOnly, agentOptions: (type, options) =>
        {
            Scoped<GuardianAgent>("guardian-allows", _ => PolicyDecision.Allow)(type, options);
            if (wardHasAPolicy)
            {
                Scoped<WardAgent>("ward-allows", _ => PolicyDecision.Allow)(type, options);
            }
        });

        var guardianId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("refund"));
        await host.DrainAsync();

        var guardian = (await host.Agents.GetRunAsync(guardianId))!;
        Assert.Equal(AgentRunStatus.Completed, guardian.Status);
        var decision = Assert.Single(await host.Harness.Store.ListGovernanceRecordsAsync(
            new GovernanceRecordQuery { Kind = GovernanceRecordKind.EffectDecision, Limit = 10 })).Record;
        Assert.NotEqual(guardianId, decision.RunId);
        Assert.Equal(reasonCode, decision.ReasonCode);
        Assert.DoesNotContain("guardian-allows", TraceOf(decision), StringComparison.Ordinal);
        Assert.Equal(wardHasAPolicy ? 1 : 0, host.Ledger.Calls.Count);
    }

    [Fact]
    public void AScopedPolicyOfAnUnregisteredEffect_FailsUseAgents_WithTheReasonOfAnUnscopedOne()
    {
        static Func<EffectRequest<IssueRefunds>, PolicyDecision> Allow() => _ => PolicyDecision.Allow;

        var scoped = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(agents => agents
            .Add<RefundAgent>(o => o.Json(AgentTestJson.Default).Policy("batch-limit", Allow()))
            .UseGovernance(EffectsOnly)));
        var unscoped = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(agents => agents
            .Add<RefundAgent>(o => o.Json(AgentTestJson.Default))
            .UseGovernance(g => EffectsOnly(g.Policy("batch-limit", Allow())))));

        Assert.Equal(unscoped.Message, scoped.Message);
        Assert.Contains("payments.batch-refund", scoped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APolicyWithNoName_OrNoCheck_IsRefused()
    {
        var options = new AgentOptions();

        Assert.Throws<ArgumentException>(() => options.Policy<IssueRefund>(" ", _ => PolicyDecision.Allow));
        Assert.Throws<ArgumentNullException>(() => options.Policy<IssueRefund>("refund-limit", null!));
    }
}
