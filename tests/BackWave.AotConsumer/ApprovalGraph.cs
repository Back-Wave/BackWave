using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed class ApprovalGraph : IAgent<Errand>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Errand>
        .Create("aot-approval")
        .Requires("aot.pay")
        .RequireApproval<Pay>(pay => pay.Cents > 200, reason: "a payment over 200 cents needs a person")
        .Propose<Pay, PayReceipt>(
            s => new Pay(s.Order, 100 + s.Bonus),
            onOutcome: (s, outcome) => s with { Receipt = outcome is EffectOutcome<PayReceipt>.Succeeded paid ? paid.Result.Id : "unpaid" })
        .Then<FinishNode>()
        .Build();
}
