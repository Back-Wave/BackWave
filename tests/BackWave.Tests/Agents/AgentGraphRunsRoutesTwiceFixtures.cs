using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public static class SharedMarks
{
    public static readonly List<string> Items = [];
}

public static class RouteCalls
{
    private static int _count;

    public static int Count => Volatile.Read(ref _count);

    public static int Next() => Interlocked.Increment(ref _count);

    public static void Reset() => Volatile.Write(ref _count, 0);
}

[AgentSignal("markup")]
public sealed partial record Markup(List<string> Marks);

public sealed record Score(int Points);

public sealed class CountingScoreConverter : JsonConverter<Score>
{
    public int Writes { get; private set; }

    public int Reads { get; private set; }

    public void Reset() => (Writes, Reads) = (0, 0);

    public override Score Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        Reads++;
        reader.Read();
        reader.Read();
        var points = reader.GetInt32();
        reader.Read();
        return new Score(points);
    }

    public override void Write(Utf8JsonWriter writer, Score value, JsonSerializerOptions options)
    {
        Writes++;
        writer.WriteStartObject();
        writer.WriteNumber("Points", value.Points);
        writer.WriteEndObject();
    }
}

[JsonSerializable(typeof(DraftState))]
[JsonSerializable(typeof(Markup))]
[JsonSerializable(typeof(Score))]
public partial class GraphTwiceTestJson : JsonSerializerContext;

public sealed class CountingRouteGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("counting-route")
        .Then<AnalyzeTicketNode>(name: "evaluate")
        .Branch(branch => branch
#pragma warning disable BW0027 // impure on purpose: the harness must catch a route that reads a static counter
            .When(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
                .Then<PageOnCallNode>()
            .Otherwise()
                .Then<DraftResponseNode>())
        .Then<FinalizeNode>()
        .Build();
}

public sealed class TallyingRouteGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("tallying-route")
        .Then<AnalyzeTicketNode>()
        .Branch(branch => branch
#pragma warning disable BW0027 // counts its calls on purpose, so a test sees that the harness ran it twice
            .When(s => RouteCalls.Next() > 0 && s.Severity == Severity.Outage)
#pragma warning restore BW0027
                .Then<PageOnCallNode>())
        .Then<FinalizeNode>()
        .Build();
}

public sealed class InPlaceRouteGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("in-place-route")
        .Then<AnalyzeTicketNode>()
        .Branch(branch => branch
            .When(s =>
            {
#pragma warning disable BW0029 // impure on purpose: a route that changes its state in place still gives one answer
                s.Trail.Add("checked");
#pragma warning restore BW0029
                return s.Trail.Count == 2;
            })
                .Then<PageOnCallNode>())
        .Then<FinalizeNode>()
        .Build();
}

public sealed class CountingReasonGraph : IAgent<SupportState>
{
    private static readonly string Smiles = string.Concat(Enumerable.Repeat("\U0001F600", 600));

    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("counting-reason")
        .Then<AnalyzeTicketNode>(name: "evaluate")
        .Branch(branch => branch
            .When(_ => true)
#pragma warning disable BW0027 // impure on purpose: the harness must catch a reason that reads a static counter
                .Fail(_ => $"{Smiles}!{RouteCalls.Next()}{Smiles}"))
#pragma warning restore BW0027
        .Then<FinalizeNode>()
        .Build();
}

public sealed class InPlaceStartGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("in-place-start")
        .Branch(branch => branch
            .When(s =>
            {
#pragma warning disable BW0029 // impure on purpose: a start route that changes its state in place still gives one answer
                s.Trail.Add("checked");
#pragma warning restore BW0029
                return true;
            })
                .Then<PageOnCallNode>())
        .Then<FinalizeNode>()
        .Build();
}

public sealed class CountingStartGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("counting-start")
        .Branch(branch => branch
#pragma warning disable BW0027 // impure on purpose: the harness must catch a route that reads a static counter
            .When(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
                .Then<PageOnCallNode>()
            .Otherwise()
                .Then<DraftResponseNode>())
        .Then<FinalizeNode>()
        .Build();
}

public sealed class CountingFoldGraph : IAgent<DraftState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("counting-fold")
        .Then<WriteDraftNode>()
        .WaitFor<EditorReview>(
            timeout: null,
#pragma warning disable BW0027 // impure on purpose: the harness must catch a fold that reads a static counter
            onSignal: (s, review) => s.With($"review {RouteCalls.Next()}"))
#pragma warning restore BW0027
        .Then<PublishNode>()
        .Build();
}

public sealed class SharedListFoldGraph : IAgent<DraftState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("shared-list-fold")
        .Then<WriteDraftNode>()
        .WaitFor<EditorReview>(
            timeout: null,
            onSignal: (s, review) =>
            {
#pragma warning disable BW0027, BW0029 // impure on purpose: the harness must catch a fold that grows a static list it returns
                SharedMarks.Items.Add("review");
                return s with { Trail = SharedMarks.Items };
#pragma warning restore BW0027, BW0029
            })
        .Then<PublishNode>()
        .Build();
}

public sealed class InPlaceFoldGraph : IAgent<DraftState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("in-place-fold")
        .Then<WriteDraftNode>()
        .WaitFor<Markup>(
            timeout: null,
            onSignal: (s, markup) =>
            {
#pragma warning disable BW0029 // impure on purpose: a fold that changes its state in place still gives one answer
                markup.Marks.Add("seen");
                s.Trail.AddRange(markup.Marks);
#pragma warning restore BW0029
                return s;
            })
        .Then<PublishNode>()
        .Build();
}

public sealed class CountingEffectGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("counting-effect")
        .Requires("payments.refund")
        .Then<TakeTicketNode>()
        .Propose<IssueRefund, RefundReceipt>(
#pragma warning disable BW0027 // impure on purpose: the harness must catch an effect factory that reads a static counter
            s => new IssueRefund(s.Order, RouteCalls.Next()),
#pragma warning restore BW0027
            onOutcome: (s, outcome) => s with { Outcome = DeskState.Describe(outcome) })
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class CountingChildGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("counting-child")
        .Requires("payments.refund")
        .Then<TakeTicketNode>()
        .Child<RefundAgent, RefundState>(
#pragma warning disable BW0027 // impure on purpose: the harness must catch a child start that reads a static counter
            start: s => new RefundState(s.Order, RouteCalls.Next()),
#pragma warning restore BW0027
            onEnd: (s, child) => s with { Outcome = DeskState.Describe(child) })
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class PlainChildGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("plain-child")
        .Then<AnalyzeTicketNode>()
        .Build();
}

public sealed class InPlaceChildEndGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("in-place-child-end")
        .Then<TakeTicketNode>()
        .Child<PlainChildGraph, SupportState>(
            start: s => new SupportState(s.Order, Severity.Low, []),
            onEnd: (s, child) =>
            {
                if (child is not ChildOutcome<SupportState>.Completed done)
                {
                    return s;
                }
#pragma warning disable BW0029 // impure on purpose: a fold that changes a child's end in place still commits what a worker commits
                done.State.Trail.Add("seen");
#pragma warning restore BW0029
                return s with { Trail = done.State.Trail };
            })
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class SharedListChildGraph : IAgent<DeskState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<DeskState>
        .Create("shared-list-child")
        .Then<TakeTicketNode>()
        .Child<PlainChildGraph, SupportState>(
            start: s =>
            {
#pragma warning disable BW0027, BW0029 // impure on purpose: the harness must catch a child start that grows a static list it passes on
                SharedMarks.Items.Add("start");
                return new SupportState(s.Order, Severity.Low, SharedMarks.Items);
#pragma warning restore BW0027, BW0029
            },
            onEnd: (s, child) => s)
        .Then<CloseTicketNode>()
        .Build();
}

public sealed class FragmentCountingRouteGraph : IAgent<SupportState>
{
    public static readonly AgentFragment<SupportState> Triage = AgentFragment<SupportState>.Create("triage", f => f
        .Then<AnalyzeTicketNode>(name: "evaluate")
        .Branch(branch => branch
#pragma warning disable BW0027 // impure on purpose: the harness must catch a route inside a fragment that reads a static counter
            .When(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
                .Then<PageOnCallNode>()
            .Otherwise()
                .Then<DraftResponseNode>()));

    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("fragment-counting-route")
        .Use(Triage)
        .Then<FinalizeNode>()
        .Build();
}

public sealed class FragmentCountingFoldGraph : IAgent<DraftState>
{
    public static readonly AgentFragment<DraftState> Review = AgentFragment<DraftState>.Create("review", f => f
        .WaitFor<EditorReview>(
            timeout: null,
#pragma warning disable BW0027 // impure on purpose: the harness must catch a fold inside a fragment that reads a static counter
            onSignal: (s, review) => s.With($"review {RouteCalls.Next()}")));
#pragma warning restore BW0027

    public static AgentDefinition Definition { get; } = AgentGraph<DraftState>
        .Create("fragment-counting-fold")
        .Then<WriteDraftNode>()
        .Use(Review)
        .Then<PublishNode>()
        .Build();
}

public sealed class CountingBeforeParallelGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("counting-before-parallel")
        .Then<PlanNode>()
        .Branch(branch => branch
#pragma warning disable BW0027 // impure on purpose: the harness must catch a route right before a Parallel block that reads a static counter
            .When(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
                .Complete())
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Join<MergeFindingsNode>())
        .Then<EvaluateNode>()
        .Build();
}

public sealed class CountingAfterParallelGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("counting-after-parallel")
        .Then<PlanNode>()
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Join<MergeFindingsNode>())
        .Branch(branch => branch
#pragma warning disable BW0027 // impure on purpose: the harness must catch the route of a Parallel block's join that reads a static counter
            .When(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
                .Then<EvaluateNode>()
            .Otherwise()
                .Then<GenerateReportNode>())
        .Build();
}

public sealed class CountingUntilGraph : IAgent<Repeating.InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Repeating.InquiryState>
        .Create("counting-until")
        .Repeat(loop => loop
            .Then<Repeating.SearchNode>()
#pragma warning disable BW0027 // impure on purpose: the harness must catch a loop's Until that reads a static counter
            .Until(_ => RouteCalls.Next() % 2 == 1)
#pragma warning restore BW0027
            .MaxIterations(3))
        .Then<Repeating.GenerateReportNode>()
        .Build();
}

public sealed class TallyingUntilGraph : IAgent<Repeating.InquiryState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Repeating.InquiryState>
        .Create("tallying-until")
        .Repeat(loop => loop
            .Then<Repeating.SearchNode>()
            .Then<Repeating.EvaluateNode>()
#pragma warning disable BW0027 // counts its calls on purpose, so a test sees that the harness ran it twice
            .Until(s => RouteCalls.Next() > 0 && s.IsSufficient)
#pragma warning restore BW0027
            .MaxIterations(3))
        .Then<Repeating.GenerateReportNode>()
        .Build();
}
