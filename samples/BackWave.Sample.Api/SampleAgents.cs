using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Pro.Dashboard;
using BackWave.Storage;

namespace BackWave.Sample.Api;

/// <summary>Registers the sample's agents, the refund effect and its policy, and the operator controls.</summary>
internal static class SampleAgents
{
    /// <summary>The queue the agents run on, which the sample's "agents" Worker Group serves.</summary>
    public const string Queue = "agents";

    public static IServiceCollection AddSampleAgents(this IServiceCollection services, bool viewRuns = true)
    {
        services.AddSingleton<IResearcher, ScriptedResearcher>();
        services.AddSingleton<FakePaymentGateway>();
        services.UseAgents(agents =>
        {
            agents.Queue = Queue;
            OpenEveryGate(agents.Controls);
            if (!viewRuns)
            {
                agents.Controls.AuthorizeViewRuns = null;
            }
            agents
                .Add<ResearchAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Limits(l => { l.MaxNodeExecutions = 50; l.MaxDuration = TimeSpan.FromDays(3); }))
                .Add<BriefAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Limits(l => l.MaxNodeExecutions = 20))
                .Add<OrderFollowUpAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Budget(RefundPolicy.Unit, BudgetMode.Hard, RefundPolicy.RunBudgetCents))
                .Add<SupportIntakeAgent>(o => o.Json(SampleAgentsJson.Default))
                .Add<ShipmentWatchAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Limits(l => { l.NodesPerSegment = ShipmentWatchAgent.NodesPerSegment; l.MaxNodeExecutions = ShipmentWatchAgent.MaxChecks + 1; }))
                .Add<OnboardingAgent>(o => o.Json(SampleAgentsJson.Default))
                .Add<ProvisionWorkspaceAgent>(o => o.Json(SampleAgentsJson.Default))
                .Add<CreateTenantDbAgent>(o => o.Json(SampleAgentsJson.Default))
                .UseGovernance(governance => governance
                    .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                    .Policy<IssueRefund>(RefundPolicy.Name, RefundPolicy.Decide)
                    .Spend<IssueRefund, RefundReceipt>(RefundPolicy.Unit, refund => RefundPolicy.Cents(refund.Amount))
                    .CheckApprover((request, _) => ValueTask.FromResult(RefundPolicy.MayApprove(request))));
        });
        return services;
    }

    /// <summary>
    /// SAMPLE ONLY. Every operator gate denies by default. This sample opens each gate that the /agents endpoints and
    /// the dashboard's agent run page use, so every endpoint and every form on the page works without a sign-in. A
    /// real host checks who asks, in each gate, with its own authorization.
    /// </summary>
    private static void OpenEveryGate(AgentControlGates gates)
    {
        gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
            gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeRerun = gates.AuthorizeBudget = gates.AuthorizeView =
                gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
        gates.AuthorizeViewGovernance =
            (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
    }

    public const string UnauthenticatedDemoTenantCookie = "sample-tenant";

    private static AgentViewAccess? ViewOf(string? tenant)
    {
        if (string.IsNullOrEmpty(tenant))
        {
            return AgentViewAccess.Everything;
        }
        try
        {
            return AgentViewAccess.Only(ScopeAttributes.Empty.With("tenant", tenant));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static void OpenEveryDashboardPermission(BackWaveAgentsDashboardOptions agents)
    {
        // Demo only: any caller can set this cookie. A real host takes the tenant from its authenticated user.
        agents.AuthorizeViewAgents = http => ValueTask.FromResult(ViewOf(http.Request.Cookies[UnauthenticatedDemoTenantCookie]));
        agents.AuthorizeViewAgentGovernance =
            _ => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
        agents.AuthorizeAgentAction = (_, _) => ValueTask.FromResult(true);
        agents.AuthorizeApprove = (_, _) => ValueTask.FromResult(true);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ResearchState))]
[JsonSerializable(typeof(ApproveScope))]
[JsonSerializable(typeof(BriefState))]
[JsonSerializable(typeof(FollowUpState))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(SupportTicket))]
[JsonSerializable(typeof(ShipmentState))]
[JsonSerializable(typeof(OnboardingState))]
internal sealed partial class SampleAgentsJson : JsonSerializerContext;
