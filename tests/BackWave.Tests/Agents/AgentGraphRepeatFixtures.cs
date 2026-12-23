using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents.Repeating;

public sealed record InquiryState(int SufficientAfter, List<string> Trail, int Searches = 0, bool IsSufficient = false)
{
    public InquiryState With(string mark) => this with { Trail = [.. Trail, mark] };
}

public sealed record ShipmentState(string OrderId, int? DeliveredAt, int Checks = 0, string Status = "in transit");

[JsonSerializable(typeof(InquiryState))]
[JsonSerializable(typeof(ShipmentState))]
public partial class RepeatTestJson : JsonSerializerContext;

public sealed class PlanNode(NodeLog log) : IAgentStep<InquiryState>
{
    public ValueTask<InquiryState> RunAsync(InquiryState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("plan"));
    }
}

public sealed class SearchNode(NodeLog log) : IAgentStep<InquiryState>
{
    public ValueTask<InquiryState> RunAsync(InquiryState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("search") with { Searches = state.Searches + 1 });
    }
}

public sealed class FlakySearchNode(NodeLog log) : IAgentStep<InquiryState>
{
    public ValueTask<InquiryState> RunAsync(InquiryState state, AgentContext context)
    {
        log.Ran(context);
        if (state.Searches == 1 && !log.Notes.Contains("search 2 failed"))
        {
            log.Note("search 2 failed");
            throw new InvalidOperationException("the search service timed out");
        }
        return ValueTask.FromResult(state.With("search") with { Searches = state.Searches + 1 });
    }
}

public sealed class EvaluateNode(NodeLog log) : IAgentStep<InquiryState>
{
    public ValueTask<InquiryState> RunAsync(InquiryState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("evaluate") with { IsSufficient = state.Searches >= state.SufficientAfter });
    }
}

public sealed class GenerateReportNode(NodeLog log) : IAgentStep<InquiryState>
{
    public ValueTask<InquiryState> RunAsync(InquiryState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("report"));
    }
}

public sealed class CheckShipmentNode(NodeLog log, TimeProvider clock) : IAgentStep<ShipmentState>
{
    public ValueTask<ShipmentState> RunAsync(ShipmentState state, AgentContext context)
    {
        log.Ran(context);
        log.Note($"check {state.Checks + 1} at {clock.GetUtcNow():O}");
        var checks = state.Checks + 1;
        return ValueTask.FromResult(state with { Checks = checks, Status = checks == state.DeliveredAt ? "delivered" : "in transit" });
    }
}

public sealed class ResearchLoopGraph : IAgent<InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<InquiryState>
        .Create("research-loop")
        .Then<PlanNode>()
        .Repeat(loop => loop
            .Then<SearchNode>()
            .Then<EvaluateNode>()
            .Until(s => s.IsSufficient)
            .MaxIterations(3))
        .Then<GenerateReportNode>()
        .Build();
}

public sealed class ShipmentWatchGraph : IAgent<ShipmentState>
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public static AgentDefinition Definition { get; } = AgentGraph<ShipmentState>
        .Create("shipment-watch")
        .Repeat(poll => poll
            .Then<CheckShipmentNode>()
            .Until(s => s.Status == "delivered")
            .MaxIterations(24)
            .Every(Interval))
        .Branch(branch => branch
            .When(s => s.Status != "delivered")
                .Fail(s => $"order {s.OrderId}: not delivered"))
        .Build();
}

public sealed class RevisionLoopGraph : IAgent<DraftState>
{
    public static readonly TimeSpan Patience = TimeSpan.FromDays(2);

    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("press-release-loop")
        .Repeat(
            revise => revise
                .Then<WriteDraftNode>()
                .WaitFor<EditorReview>(
                    timeout: Patience,
                    onSignal: (s, review) => s.Apply(review),
                    onTimeout: late => late.Then<EscalateNode>())
                .Until(s => s.Approved)
                .MaxIterations(3),
            name: "revise")
        .Branch(branch => branch
            .When(s => s.Approved)
                .Then<PublishNode>()
            .Otherwise()
                .Then<ArchiveNode>())
        .Build();
}

public sealed class RefundLoopGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("refund-loop")
        .Requires("payments.refund")
        .Repeat(loop => loop
            .Then<TakeTicketNode>()
            .Propose<IssueRefund, RefundReceipt>(
                s => new IssueRefund(s.Order, s.Amount),
                onOutcome: (s, outcome) => s.With("fold") with { Outcome = DeskState.Describe(outcome) })
            .MaxIterations(3))
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class ChildLoopGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("child-loop")
        .Requires("payments.refund")
        .Repeat(loop => loop
            .Child<RefundAgent, RefundState>(
                start: s => new RefundState(s.Order, s.Amount),
                onEnd: (s, child) => s.With("fold") with { Outcome = DeskState.Describe(child) })
            .MaxIterations(3))
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class ParallelLoopGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("parallel-loop")
        .Repeat(loop => loop
            .Then<Agents.PlanNode>()
            .Parallel(parallel => parallel
                .Branch<SearchWebNode>()
                .Branch<SearchDocumentsNode>()
                .Join<MergeFindingsNode>())
            .MaxIterations(3))
        .Then<Agents.GenerateReportNode>()
        .Build();
}

public sealed class FlakyLoopGraph : IAgent<InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<InquiryState>
        .Create("flaky-loop")
        .Then<PlanNode>()
        .Repeat(loop => loop
            .Then<FlakySearchNode>(name: "search")
            .Then<EvaluateNode>()
            .MaxIterations(3))
        .Then<GenerateReportNode>()
        .Build();
}

public sealed class NestedLoopGraph : IAgent<InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<InquiryState>
        .Create("nested-loop")
        .Repeat(outer => outer
            .Then<PlanNode>()
            .Repeat(inner => inner
                .Then<SearchNode>()
                .MaxIterations(2))
            .Then<EvaluateNode>()
            .MaxIterations(2))
        .Then<GenerateReportNode>()
        .Build();
}

public static class InquiryFragments
{
    public static readonly AgentFragment<InquiryState> DeepSearch = AgentFragment<InquiryState>.Create("deep-search", f => f
        .Repeat(loop => loop
            .Then<SearchNode>()
            .Then<EvaluateNode>()
            .Until(s => s.IsSufficient)
            .MaxIterations(2)));
}

public sealed class FragmentLoopGraph : IAgent<InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<InquiryState>
        .Create("fragment-loop")
        .Then<PlanNode>()
        .Use(InquiryFragments.DeepSearch, name: "first")
        .Use(InquiryFragments.DeepSearch, name: "second")
        .Then<GenerateReportNode>()
        .Build();
}
