using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sample.Api;

/// <summary>Registers the sample's agents, the refund effect and its policy, and the operator controls.</summary>
internal static class SampleAgents
{
    /// <summary>The queue the agents run on, which the sample's "agents" Worker Group serves.</summary>
    public const string Queue = "agents";

    public static string OffReason(StoreKind store)
        => $"Agents are off on the {store} store: the sample turns Agents on only for In-Memory, Postgres, and SQLite.";

    public static IServiceCollection AddSampleAgents(this IServiceCollection services)
    {
        services.AddSingleton<IResearcher, ScriptedResearcher>();
        services.AddSingleton<FakePaymentGateway>();
        services.UseAgents(agents =>
        {
            agents.Queue = Queue;
            OpenEveryGate(agents.Controls);
            agents
                .Add<ResearchAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Limits(l => { l.MaxNodeExecutions = 50; l.MaxDuration = TimeSpan.FromDays(3); }))
                .Add<OrderFollowUpAgent>(o => o
                    .Json(SampleAgentsJson.Default)
                    .Budget(RefundPolicy.Unit, BudgetMode.Hard, RefundPolicy.RunBudgetCents))
                .Add<SupportIntakeAgent>(o => o.Json(SampleAgentsJson.Default))
                .UseGovernance(governance => governance
                    .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                    .Policy<IssueRefund>(RefundPolicy.Name, RefundPolicy.Decide)
                    .Spend<IssueRefund, RefundReceipt>(RefundPolicy.Unit, refund => RefundPolicy.Cents(refund.Amount))
                    .CheckApprover((request, _) => ValueTask.FromResult(RefundPolicy.MayApprove(request))));
        });
        return services;
    }

    /// <summary>
    /// SAMPLE ONLY. Every operator gate denies by default. This sample opens each gate the /agents endpoints use,
    /// so they work without a sign-in. A real host checks who asks, in each gate, with its own authorization.
    /// </summary>
    private static void OpenEveryGate(AgentControlGates gates)
    {
        gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
            gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeRerun = gates.AuthorizeView =
                gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
        gates.AuthorizeViewGovernance =
            (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ResearchState))]
[JsonSerializable(typeof(ApproveScope))]
[JsonSerializable(typeof(FollowUpState))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(SupportTicket))]
internal sealed partial class SampleAgentsJson : JsonSerializerContext;
