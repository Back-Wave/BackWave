using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record DraftState(string Title, List<string> Trail, bool Approved = false, string? Notes = null)
{
    public DraftState With(string mark) => this with { Trail = [.. Trail, mark] };

    public DraftState Apply(EditorReview review) => With(review.Approved ? "approved" : "rejected") with { Approved = review.Approved, Notes = review.Notes };
}

[AgentSignal("editor-review")]
public sealed partial record EditorReview(bool Approved, string? Notes);

public sealed record ChildEndLookalike(string Reason) : IAgentSignal
{
    public static string SignalName => "child:lookalike";
}

public sealed record DeskState(string Order, decimal Amount, List<string> Trail, string Ward = "complete", string? Outcome = null)
{
    public DeskState With(string mark) => this with { Trail = [.. Trail, mark] };

    public static string Describe(EffectOutcome<RefundReceipt> outcome) => outcome switch
    {
        EffectOutcome<RefundReceipt>.Succeeded succeeded => $"refunded {succeeded.Result.RefundId}",
        EffectOutcome<RefundReceipt>.Denied denied => $"denied: {denied.Reason}",
        EffectOutcome<RefundReceipt>.Unknown unknown => $"unknown: {unknown.Reason}",
        _ => "no outcome",
    };

    public static string Describe(ChildOutcome<RefundState> child) => child switch
    {
        ChildOutcome<RefundState>.Completed completed => $"child completed: {completed.State.Outcome}",
        _ => $"child ended: {child.GetType().Name}",
    };
}

[JsonSerializable(typeof(DraftState))]
[JsonSerializable(typeof(EditorReview))]
[JsonSerializable(typeof(DeskState))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(FindingsState))]
public partial class GraphDurableTestJson : JsonSerializerContext;

public sealed class WriteDraftNode(NodeLog log) : IAgentStep<DraftState>
{
    public ValueTask<DraftState> RunAsync(DraftState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("write"));
    }
}

public sealed class PublishNode(NodeLog log) : IAgentStep<DraftState>
{
    public ValueTask<DraftState> RunAsync(DraftState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("publish"));
    }
}

public sealed class EscalateNode(NodeLog log) : IAgentStep<DraftState>
{
    public ValueTask<DraftState> RunAsync(DraftState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("escalate"));
    }
}

public sealed class ArchiveNode(NodeLog log) : IAgentStep<DraftState>
{
    public ValueTask<DraftState> RunAsync(DraftState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("archive"));
    }
}

public sealed class TakeTicketNode(NodeLog log) : IAgentStep<DeskState>
{
    public ValueTask<DeskState> RunAsync(DeskState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("take"));
    }
}

public sealed class CloseTicketNode(NodeLog log) : IAgentStep<DeskState>
{
    public ValueTask<DeskState> RunAsync(DeskState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("close"));
    }
}

public sealed class PressReleaseGraph : IAgent<DraftState>
{
    public static readonly TimeSpan Patience = TimeSpan.FromDays(2);

    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("press-release")
        .Then<WriteDraftNode>()
        .WaitFor<EditorReview>(
            timeout: Patience,
            onSignal: (s, review) => s.Apply(review),
            onTimeout: late => late.Then<EscalateNode>())
        .Branch(branch => branch
            .When(s => s.Approved)
                .Then<PublishNode>()
            .Otherwise()
                .Then<ArchiveNode>())
        .Build();
}

public sealed class DeadlineGraph : IAgent<DraftState>
{
    public static readonly TimeSpan Patience = TimeSpan.FromHours(6);

    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("deadline")
        .Then<WriteDraftNode>()
        .Branch(branch => branch
            .When(s => s.Title == "embargoed")
                .WaitFor<EditorReview>(
                    timeout: Patience,
                    onSignal: (s, review) => s.Apply(review),
                    onTimeout: late => late.Fail(s => $"no editor answered for '{s.Title}' in time"))
            .Otherwise()
                .WaitFor<EditorReview>(
                    timeout: Patience,
                    onSignal: (s, review) => s.Apply(review),
                    onTimeout: late => late.Then<ArchiveNode>().Complete(),
                    name: "open-review"))
        .Then<PublishNode>()
        .Build();
}

public sealed class PatientGraph : IAgent<DraftState>
{
    public static readonly TimeSpan Patience = TimeSpan.FromHours(6);

    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("patient")
        .Branch(branch => branch
            .When(s => s.Title == "forever")
                .WaitFor<EditorReview>(timeout: null, onSignal: (s, review) => s.Apply(review), name: "forever"))
        .WaitFor<EditorReview>(timeout: Patience, onSignal: (s, review) => s.Apply(review))
        .Then<PublishNode>()
        .Build();
}

public sealed class BadFoldGraph : IAgent<DraftState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("bad-fold")
        .WaitFor<EditorReview>(
            timeout: null,
            onSignal: (s, review) => s.Title switch
            {
                "throw" => throw new InvalidOperationException("the fold read a missing note"),
                "null" => null!,
                _ => s.Apply(review),
            })
        .Then<PublishNode>()
        .Build();
}

public sealed class FollowUpGraph : IAgent<DeskState>
{
    public static readonly TimeSpan Wait = TimeSpan.FromDays(1);

    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("follow-up")
        .Then<TakeTicketNode>()
        .Delay(Wait)
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class SnoozeGraph : IAgent<DeskState>
{
    public static readonly TimeSpan Wait = TimeSpan.FromDays(1);

    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("snooze")
        .Delay(Wait)
        .Then<TakeTicketNode>()
        .Branch(branch => branch
            .When(s => s.Amount > 100m)
                .Delay(Wait)
                .Then<TakeTicketNode>(name: "recheck"))
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class RefundProposalGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("refund-proposal")
        .Requires("payments.refund")
        .Then<TakeTicketNode>()
        .Propose<IssueRefund, RefundReceipt>(
            s => new IssueRefund(s.Order, s.Amount),
            onOutcome: (s, outcome) => s.With("fold") with { Outcome = DeskState.Describe(outcome) })
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class RefundDeskGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("refund-desk")
        .Requires("payments.refund")
        .Then<TakeTicketNode>()
        .Child<RefundAgent, RefundState>(
            start: s => new RefundState(s.Order, s.Amount),
            onEnd: (s, child) => s.With("fold") with { Outcome = DeskState.Describe(child) })
        .Then<CloseTicketNode>()
        .Build();
}

/// <summary>
/// Durable positions inside fragments: <see cref="ReviewedRefund"/> waits for an editor's review, then proposes the
/// refund, and <see cref="ChildRefund"/> starts the refund as a child run.
/// </summary>
public static class DeskFragments
{
    public static readonly AgentFragment<DeskState> ReviewedRefund = AgentFragment<DeskState>.Create("reviewed-refund", f => f
        .WaitFor<EditorReview>(timeout: null, onSignal: (s, review) => s.With(review.Approved ? "approved" : "rejected"))
        .Propose<IssueRefund, RefundReceipt>(
            s => new IssueRefund(s.Order, s.Amount),
            onOutcome: (s, outcome) => s.With("fold") with { Outcome = DeskState.Describe(outcome) }));

    public static readonly AgentFragment<DeskState> ChildRefund = AgentFragment<DeskState>.Create("child-refund", f => f
        .Child<RefundAgent, RefundState>(start: s => new RefundState(s.Order, s.Amount), onEnd: (s, _) => s));
}

public sealed class ReviewedRefundGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("reviewed-refund-desk")
        .Requires("payments.refund")
        .Then<TakeTicketNode>()
        .Use(DeskFragments.ReviewedRefund, name: "approval")
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class WardDeskGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("ward-desk")
        .Child<WardAgent, WardState>(
            start: s => new WardState(s.Ward),
            onEnd: (s, child) => s with { Outcome = GuardianAgent.Describe(child) })
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class BadFactoryGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("bad-factory")
        .Requires("payments.refund")
        .Branch(branch => branch
            .When(s => s.Order == "orphan")
                .Child<RefundAgent, RefundState>(
                    start: s => s.Amount < 0m ? null! : throw new InvalidOperationException("the ticket has no order"),
                    onEnd: (s, _) => s))
        .Propose<IssueRefund, RefundReceipt>(
            s => s.Order == "throw" ? throw new InvalidOperationException("the amount is not a number") : new IssueRefund(s.Order, s.Amount),
            onOutcome: (s, outcome) => s with { Outcome = DeskState.Describe(outcome) })
        .Build();
}

public sealed class ReviewedResearchGraph : IAgent<FindingsState>
{
    public static readonly TimeSpan Patience = TimeSpan.FromDays(2);

    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("reviewed-research")
        .Then<PlanNode>()
        .WaitFor<EditorReview>(
            timeout: Patience,
            onSignal: (s, review) => s.With(review.Approved ? "approved" : "rejected"),
            onTimeout: late => late
                .Parallel(block => block
                    .Branch<SearchDatabaseNode>()
                    .Branch<SearchDocumentsNode>()
                    .Join<MergeFindingsNode>(name: "late-merge"))
                .Complete())
        .Parallel(block => block
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>(name: "docs")
            .Join<MergeFindingsNode>())
        .Then<GenerateReportNode>()
        .Build();
}

public sealed class FundedResearchGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("funded-research")
        .Requires("payments.refund")
        .Then<PlanNode>()
        .Propose<IssueRefund, RefundReceipt>(
            _ => new IssueRefund("order-1", 10m),
            onOutcome: (s, outcome) => s.With(outcome is EffectOutcome<RefundReceipt>.Succeeded ? "paid" : "unpaid"))
        .Parallel(block => block
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Join<MergeFindingsNode>())
        .Then<GenerateReportNode>()
        .Build();
}
