using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record SupportCase(string Order, decimal Amount, List<string> Trail, bool Transfer = false, string? Outcome = null)
{
    public SupportCase With(string mark) => this with { Trail = [.. Trail, mark] };

    public SupportCase Fold<TResult>(EffectOutcome<TResult> outcome) => With("fold") with
    {
        Outcome = outcome switch
        {
            EffectOutcome<TResult>.Succeeded => "succeeded",
            EffectOutcome<TResult>.Denied denied => $"denied: {denied.Reason}",
            EffectOutcome<TResult>.Unknown unknown => $"unknown: {unknown.Reason}",
            _ => "no outcome",
        },
    };
}

public sealed record TransferReceipt(string TransferId);

[Effect("payments.transfer", Requires = ["payments.transfer"])]
public sealed partial record TransferFunds(string Order, string ToAccount, decimal Amount) : IEffect<TransferReceipt>;

public sealed class TransferHandler : IEffectHandler<TransferFunds, TransferReceipt>
{
    public ValueTask<TransferReceipt> DispatchAsync(TransferFunds effect, EffectContext context, CancellationToken cancellationToken)
        => throw new InvalidOperationException("No test allows a transfer, so none may dispatch.");
}

[JsonSerializable(typeof(SupportCase))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
public partial class GraphApprovalTestJson : JsonSerializerContext;

public sealed class ReadCustomerNode(NodeLog log) : IAgentStep<SupportCase>
{
    public ValueTask<SupportCase> RunAsync(SupportCase state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("read"));
    }
}

public sealed class ResolveCaseNode(NodeLog log) : IAgentStep<SupportCase>
{
    public ValueTask<SupportCase> RunAsync(SupportCase state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("resolve"));
    }
}

public sealed class CustomerSupportGraph : IAgent<SupportCase>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportCase>
        .Create("customer-support")
        .Version(2)
        .Requires("customers.read", "tickets.update", "payments.refund")
        .RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "a refund over 50.00 needs a person")
        .Then<ReadCustomerNode>()
        .Branch(branch => branch
            .When(s => s.Transfer, label: "transfer")
                .Propose<TransferFunds, TransferReceipt>(s => new TransferFunds(s.Order, "savings", s.Amount), onOutcome: (s, outcome) => s.Fold(outcome))
            .Otherwise()
                .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), onOutcome: (s, outcome) => s.Fold(outcome)))
        .Then<ResolveCaseNode>()
        .Build();
}

public sealed class BrittleSupportGraph : IAgent<SupportCase>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportCase>
        .Create("brittle-support")
        .Requires("payments.refund")
        .RequireApproval<IssueRefund>(_ => throw new InvalidOperationException("the predicate read a field the refund lacks"), reason: "never asked")
        .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), onOutcome: (s, outcome) => s.Fold(outcome))
        .Then<ResolveCaseNode>()
        .Build();
}

public sealed class BatchApprovalGraph : IAgent<SupportCase>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportCase>
        .Create("batch-support")
        .Requires("payments.refund")
        .RequireApproval<IssueRefunds>(batch => batch.Lines.Count > 10, reason: "a batch of more than 10 refunds needs a person")
        .Then<ReadCustomerNode>()
        .Build();
}

/// <summary>Requires nothing itself: the refund capability comes from <see cref="RefundAgent"/>, which it includes and whose node proposes the refund.</summary>
public sealed class IncludedRefundApprovalGraph : IAgent<RefundState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<RefundState>
        .Create("included-refund-desk")
        .RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "a refund over 50.00 needs a person")
        .Include<RefundAgent>("refund")
        .Then<UseAndInclude.WrapUpStep<RefundState>>()
        .Build();
}

/// <summary>Proposes a refund on each of two passes of a loop, so each pass is decided on its own.</summary>
public sealed class LoopedRefundApprovalGraph : IAgent<SupportCase>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportCase>
        .Create("looped-support")
        .Requires("payments.refund")
        .RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "a refund over 50.00 needs a person")
        .Repeat(loop => loop
            .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), onOutcome: (s, outcome) => s.Fold(outcome))
            .MaxIterations(2))
        .Then<ResolveCaseNode>()
        .Build();
}

public static class SupportFragments
{
    public static readonly AgentFragment<SupportCase> Refund = AgentFragment<SupportCase>.Create("refund", f => f
        .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), onOutcome: (s, outcome) => s.Fold(outcome)));
}

/// <summary>Proposes its refund from inside a fragment, under the fragment's prefix.</summary>
public sealed class FragmentRefundApprovalGraph : IAgent<SupportCase>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportCase>
        .Create("fragment-support")
        .Requires("payments.refund")
        .RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "a refund over 50.00 needs a person")
        .Then<ReadCustomerNode>()
        .Use(SupportFragments.Refund)
        .Then<ResolveCaseNode>()
        .Build();
}
