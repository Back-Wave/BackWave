using Microsoft.CodeAnalysis;

namespace BackWave.SourceGenerators.Tests;

public sealed class RoutePurityGraphBuilderTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using BackWave.Pro.Agents;

        namespace Demo;

        public sealed record Finding(decimal Score);

        public sealed record ResearchState(
            int Round, List<Finding> Findings, DateTime LastFoundAt, DateTime Deadline, bool IsSufficient, bool PastDeadline, string? Note = null);

        public sealed record Receipt(int Cents);

        public sealed record Refund(int Cents) : IEffect<Receipt>, IEffectContract
        {
            public static string EffectName => "payments.refund";

            public static IReadOnlyList<string> RequiredCapabilities => ["payments.refund"];
        }

        public sealed record Review(bool Approved) : IAgentSignal
        {
            public static string SignalName => "review";
        }

        public sealed record ChildState(int Round);

        public sealed class ChildAgent : IAgent<ChildState>
        {
            public static AgentDefinition Definition => throw new NotSupportedException();
        }

        public sealed class SearchNode : IAgentStep<ResearchState>
        {
            public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context) => ValueTask.FromResult(state);
        }

        public sealed class WrapUpNode : IAgentStep<ResearchState>
        {
            public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context) => ValueTask.FromResult(state);
        }

        """;

    private const string ReadsTheClock =
        "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. "
        + "Compare the time in a node and store the result, or use WaitFor with a timeout.";

    [Fact]
    public void TheFollowupExamples_OnTheRealBuilder_GiveExactlyTheirDiagnostics()
    {
        var diagnostics = Run("""
            public interface IFeatureFlags { bool IsOn(string name); }

            public static class Scoring
            {
                public static bool IsEnough(ResearchState s) => s.Findings.Count >= 3 && s.Findings.All(f => f.Score > 0.5m);
            }

            public sealed class ResearchGraph(IFeatureFlags featureFlags)
            {
                private readonly IFeatureFlags _featureFlags = featureFlags;

                public AgentDefinition Build()
                {
                    var cutoff = DateTime.UtcNow.AddHours(-1);

                    return AgentGraph<ResearchState>.Create("research")
                        .Repeat(loop => loop.Then<SearchNode>().Until(s => s.IsSufficient), name: "a")
                        .Repeat(loop => loop.Then<SearchNode>(name: "b-search").Until(s => s.Findings.Count(f => f.Score > 0.8m) >= 3), name: "b")
                        .Repeat(loop => loop.Then<SearchNode>(name: "c-search").Until(s => s is { Round: > 5 } or { Findings.Count: > 50 }), name: "c")
                        .Repeat(loop => loop.Then<SearchNode>(name: "d-search").Until(s => Scoring.IsEnough(s)), name: "d")

                        .Repeat(loop => loop.Then<SearchNode>(name: "e-search").Until(s => s.LastFoundAt < cutoff), name: "e")
                        .Repeat(loop => loop.Then<SearchNode>(name: "f-search").Until(s => DateTime.UtcNow > s.Deadline), name: "f")
                        .Branch(branch => branch.When(s => _featureFlags.IsOn("fast-refund")).Then<WrapUpNode>())
                        .Repeat(loop => loop.Then<SearchNode>(name: "g-search").Until(s => s.Findings.Remove(s.Findings[0])), name: "g")
                        .Build();
                }
            }
            """);

        Assert.Equal(
            [
                "BW0027 'cutoff': The route captures 'cutoff'. A route can read only its state. Write the value into the state in a node, then read it here.",
                ReadsTheClock,
                "BW0027 '_featureFlags': The route captures 'this'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0029 's.Findings.Remove(s.Findings[0])': The route changes state (List.Remove). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheFollowupsFix_ANodeThatStoresTheTime_AndABranchThatReadsIt_GivesNoDiagnostic()
    {
        var diagnostics = Run("""
            public sealed class CheckDeadlineNode(TimeProvider clock) : IAgentStep<ResearchState>
            {
                public ValueTask<ResearchState> RunAsync(ResearchState s, AgentContext context)
                    => ValueTask.FromResult(s with { PastDeadline = clock.GetUtcNow() > s.Deadline });
            }

            public static class ResearchGraph
            {
                public static AgentDefinition Definition { get; } = AgentGraph<ResearchState>.Create("research")
                    .Then<CheckDeadlineNode>()
                    .Branch(b => b.When(s => s.PastDeadline).Then<WrapUpNode>()
                                  .Otherwise().Then<SearchNode>())
                    .Build();
            }
            """);

        Assert.Empty(diagnostics);
    }

    public static TheoryData<string, string> RouteParameters => new()
    {
        { "AgentBranchBuilder.When", ".Branch(b => b.When(s => DateTime.UtcNow > s.Deadline).Then<WrapUpNode>())" },
        { "AgentBranchArm.When", ".Branch(b => b.When(s => s.PastDeadline).Then<WrapUpNode>().When(s => DateTime.UtcNow > s.Deadline).Then<WrapUpNode>(name: \"late\"))" },
        { "AgentBranchArm.Fail", ".Branch(b => b.When(s => s.PastDeadline).Fail(s => $\"late at {DateTime.UtcNow}\"))" },
        { "AgentLoop.Until", ".Repeat(loop => loop.Then<WrapUpNode>().Until(s => DateTime.UtcNow > s.Deadline))" },
        { "AgentTimeoutPath.Fail", ".WaitFor<Review>(TimeSpan.FromDays(1), (s, r) => s with { IsSufficient = r.Approved }, late => late.Fail(s => $\"late at {DateTime.UtcNow}\"))" },
        { "WaitFor onSignal", ".WaitFor<Review>(TimeSpan.FromDays(1), (s, r) => s with { LastFoundAt = DateTime.UtcNow })" },
        { "Propose effect", ".Propose<Refund, Receipt>(s => new Refund(DateTime.UtcNow.Second), (s, outcome) => s)" },
        { "Propose onOutcome", ".Propose<Refund, Receipt>(s => new Refund(s.Round), (s, outcome) => s with { LastFoundAt = DateTime.UtcNow })" },
        { "Child start", ".Child<ChildAgent, ChildState>(s => new ChildState(DateTime.UtcNow.Second), (s, end) => s)" },
        { "Child onEnd", ".Child<ChildAgent, ChildState>(s => new ChildState(s.Round), (s, end) => s with { LastFoundAt = DateTime.UtcNow })" },
    };

    [Theory]
    [MemberData(nameof(RouteParameters))]
    public void EachRouteParameterOfTheBuilder_IsChecked(string parameter, string call)
    {
        var diagnostics = Run($$"""
            public static class ResearchGraph
            {
                public static AgentDefinition Definition { get; } = AgentGraph<ResearchState>.Create("research")
                    .Then<SearchNode>()
                    {{call}}
                    .Build();
            }
            """);

        Assert.True(diagnostics is [ReadsTheClock], $"{parameter}: {string.Join(" | ", diagnostics)}");
    }

    [Fact]
    public void EachRule_FiresOnARealBuilderCall_AsTheGraphDocsShowIt()
    {
        var diagnostics = Run("""
            public sealed record Draft(string Reference, List<string> Notes, DateTime LastFoundAt, DateTime Deadline);

            public sealed record EditorReview(string Notes) : IAgentSignal
            {
                public static string SignalName => "editor-review";
            }

            public sealed class DraftNode : IAgentStep<Draft>
            {
                public ValueTask<Draft> RunAsync(Draft state, AgentContext context) => ValueTask.FromResult(state);
            }

            public sealed class DraftChild : IAgent<ChildState>
            {
                public static AgentDefinition Definition => throw new NotSupportedException();
            }

            public static class Amounts
            {
                public static Task<int> LoadAsync(string reference) => throw new NotSupportedException(reference);
            }

            public static class DraftGraph
            {
                public static AgentDefinition Create()
                {
                    var cutoff = DateTime.UtcNow.AddHours(-1);

                    return AgentGraph<Draft>.Create("draft")
                        .Repeat(loop => loop.Then<DraftNode>()
                            .Until(s => s.LastFoundAt < cutoff)
                            .MaxIterations(3))
                        .Branch(b => b
                            .When(s => DateTime.UtcNow > s.Deadline).Then<DraftNode>(name: "late")
                            .When(s => System.Text.RegularExpressions.Regex.IsMatch(s.Reference, "^ord-")).Then<DraftNode>(name: "order"))
                        .WaitFor<EditorReview>(TimeSpan.FromDays(2), onSignal: (s, review) => { s.Notes.Add(review.Notes); return s; })
                        .Child<DraftChild, ChildState>(start: s => new ChildState(Amounts.LoadAsync(s.Reference).Result), onEnd: (s, _) => s)
                        .Build();
                }
            }
            """);

        Assert.Equal(
            [
                "BW0027 'cutoff': The route captures 'cutoff'. A route can read only its state. Write the value into the state in a node, then read it here.",
                ReadsTheClock,
                "BW0031 'System.Text.RegularExpressions.Regex.IsMatch(s.Reference, \"^ord-\")': The route calls 'Regex.IsMatch', which has no source in this compilation " +
                    "and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
                "BW0029 's.Notes.Add(review.Notes)': The route changes state (List.Add). Return a new value with 'with' in a node.",
                "BW0030 'Amounts.LoadAsync(s.Reference).Result': The route blocks (Task.Result). A route must return at once. " +
                    "Await the work in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheEqualsOfACompiledStruct_IsAllowed_UnlessAnotherRuleNamesIt()
    {
        var diagnostics = Run("""
            public static class ResearchGraph
            {
                public static AgentDefinition Definition { get; } = AgentGraph<ResearchState>.Create("research")
                    .Repeat(loop => loop.Then<SearchNode>().Until(s => s.Deadline.Equals(s.LastFoundAt) || default(ValueTask).Equals(default(ValueTask))))
                    .Build();
            }
            """);

        Assert.Equal(["BW0030"], diagnostics.Select(d => d[..6]));
    }

    [Fact]
    public void AGraphWhosePureRoutesUseEveryRouteParameter_GivesNoDiagnostic()
    {
        var diagnostics = Run("""
            public static class Limits
            {
                public const int MaxRounds = 5;

                [AgentPure]
                public static bool LooksLikeOrderId(string? text) => text is not null && System.Text.RegularExpressions.Regex.IsMatch(text, "^ord-");
            }

            public static class ResearchGraph
            {
                public static AgentDefinition Definition { get; } = AgentGraph<ResearchState>.Create("research")
                    .Repeat(loop => loop
                        .Then<SearchNode>()
                        .Until(s => s.IsSufficient || s.Findings.Count(f => f.Score > 0.8m) >= 3 || s.Round >= Limits.MaxRounds))
                    .Branch(b => b
                        .When(s => s.PastDeadline).Fail(s => $"round {s.Round}: past the deadline")
                        .When(s => Limits.LooksLikeOrderId(s.Note)).Then<WrapUpNode>()
                        .Otherwise().Then<SearchNode>(name: "search-more"))
                    .WaitFor<Review>(
                        TimeSpan.FromDays(2),
                        onSignal: (s, review) => s with { IsSufficient = review.Approved },
                        onTimeout: late => late.Fail(s => $"no review after round {s.Round}"))
                    .Propose<Refund, Receipt>(
                        s => new Refund(s.Round * 100),
                        onOutcome: (s, outcome) => outcome is EffectOutcome<Receipt>.Succeeded paid ? s with { Note = $"paid {paid.Result.Cents}" } : s)
                    .Child<ChildAgent, ChildState>(
                        start: s => new ChildState(s.Round),
                        onEnd: (s, end) => end is ChildOutcome<ChildState>.Completed done ? s with { Round = done.State.Round } : s)
                    .Build();
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ARequireApprovalPredicate_IsAPolicy_NotARoute_SoTheAnalyzerDoesNotCheckIt()
    {
        var diagnostics = Run("""
            public static class ResearchGraph
            {
                public static AgentDefinition Create(int limitCents) => AgentGraph<ResearchState>.Create("research")
                    .RequireApproval<Refund>(refund => refund.Cents > limitCents, reason: "a large refund needs a person")
                    .Then<SearchNode>()
                    .Build();
            }
            """);

        Assert.Empty(diagnostics);
    }

    private static string[] Run(string source) =>
        AnalyzerHarness.Run(new RoutePurityAnalyzer(), [Prelude + source])
            .Select(Describe)
            .ToArray();

    private static string Describe(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
        return $"{diagnostic.Id} '{span}': {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
