using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public sealed record FollowUpState(string OrderId, decimal RefundAmount, string? Outcome);

public sealed record RefundReceipt(string RefundId, string OrderId, decimal Amount);

/// <summary>A refund to the buyer. Every dispatch runs the governance policies first.</summary>
[Effect("payments.refund", Requires = ["payments.refund"])]
public sealed partial record IssueRefund(string OrderId, decimal Amount) : IEffect<RefundReceipt>;

/// <summary>
/// A late order's follow-up, with no AI in it: proposes a refund to the buyer, waits while the refund policy
/// asks a person to approve it, and records how it ended.
/// </summary>
[Agent("order-follow-up", Requires = ["payments.refund"])]
public sealed partial class OrderFollowUpAgent
{
    [AgentNode(Start = true)]
    public NodeResult<FollowUpState> ProposeRefund(FollowUpState state)
        => Effect(state, new IssueRefund(state.OrderId, state.RefundAmount), then: Next.Record);

    [AgentNode]
    public NodeResult<FollowUpState> Record(FollowUpState state, AgentContext context)
        => Complete(state with { Outcome = Describe(context.Outcome<RefundReceipt>()) });

    public static string Describe(EffectOutcome<RefundReceipt>? outcome) => outcome switch
    {
        EffectOutcome<RefundReceipt>.Succeeded s => $"refunded {s.Result.Amount:0.00} as {s.Result.RefundId}",
        EffectOutcome<RefundReceipt>.Denied d => $"refund denied: {d.Reason}",
        EffectOutcome<RefundReceipt>.Unknown u => $"refund outcome unknown: {u.Reason}",
        _ => "no refund proposed",
    };
}

/// <summary>The refund rule: a small refund goes out at once, and a larger one needs a person's approval.</summary>
public static class RefundPolicy
{
    public const string Name = "refund-approval";
    public const decimal AutoApproveLimit = 50m;

    /// <summary>Each run may refund at most this many cents in total (a Hard budget).</summary>
    public const long RunBudgetCents = 50_000;

    public const string Unit = "usd-cents";

    public static PolicyDecision Decide(EffectRequest<IssueRefund> request)
        => request.Effect.Amount <= AutoApproveLimit || request.Approver is not null
            ? PolicyDecision.Allow
            : PolicyDecision.RequireApproval($"a refund of {request.Effect.Amount:0.00} is over {AutoApproveLimit:0.00}");

    public static long Cents(decimal amount) => (long)decimal.Round(amount * 100m);

    /// <summary>No one approves a refund on a run they started.</summary>
    public static bool MayApprove(AgentApproverRequest request)
        => !string.Equals(request.Approver, request.Principal, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A fake payment gateway in this process. It refunds each idempotency key once.</summary>
public sealed class FakePaymentGateway
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RefundReceipt> _refunds = [];

    public RefundReceipt Refund(string idempotencyKey, string orderId, decimal amount)
    {
        lock (_gate)
        {
            if (!_refunds.TryGetValue(idempotencyKey, out var receipt))
            {
                receipt = new RefundReceipt($"rf_{_refunds.Count + 1:D4}", orderId, amount);
                _refunds.Add(idempotencyKey, receipt);
            }
            return receipt;
        }
    }
}

public sealed class RefundHandler(FakePaymentGateway gateway) : IEffectHandler<IssueRefund, RefundReceipt>
{
    public ValueTask<RefundReceipt> DispatchAsync(IssueRefund effect, EffectContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(gateway.Refund(context.IdempotencyKey, effect.OrderId, effect.Amount));
}
