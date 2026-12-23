using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using BackWave.Pro.Agents;
using BackWave.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BackWave.SourceGenerators.Tests;

public sealed class AgentDeclaredEdgesTests
{
    private const string Usings = """
        using System;
        using System.Threading.Tasks;
        using BackWave.Pro.Agents;

        namespace Demo;

        public sealed record S(int N);

        public sealed record Receipt(int Cents);

        [AgentSignal("go")]
        public sealed partial record Go(int Steps);

        [Effect("payments.refund")]
        public sealed partial record Refund(int Cents) : IEffect<Receipt>;

        [Agent("child")]
        public sealed partial class ChildAgent
        {
            [AgentNode(Start = true)]
            public NodeResult<S> Only(S state) => Complete(state);
        }

        """;

    [Fact]
    public void NextCompleteAndFail_AreEdgesToTheNodeAndToEachEnd()
    {
        var topology = Topology("""
            [Agent("basic")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> First(S state) => Next.Second(state with { N = 1 });

                [AgentNode]
                public NodeResult<S> Second(S state) => state.N > 0 ? Complete(state) : Fail("empty");
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [Edge("First", "Second"), Edge("Second", AgentTopology.Completed), Edge("Second", AgentTopology.Failed)],
            topology.Edges);
        AssertChart(topology, "basic");
    }

    [Fact]
    public void AnEffect_IsAnEdgeToItsThenNode_NamedForTheEffect()
    {
        var topology = Topology("""
            [Agent("effects")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Typed(S state) => Effect(state, new Refund(state.N), then: Next.Raw);

                [AgentNode]
                public NodeResult<S> Raw(S state) => Effect(state, new Proposal("payments.refund", default), then: s => Next.Explicit(s));

                [AgentNode]
                public NodeResult<S> Explicit(S state)
                {
                    Refund refund = new(state.N);
                    return Effect<Refund>(state, refund, Next.Done);
                }

                [AgentNode]
                public NodeResult<S> Done(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [
                Edge("Typed", "Raw", "propose Refund"), Edge("Raw", "Explicit", "propose"), Edge("Explicit", "Done", "propose Refund"),
                Edge("Done", AgentTopology.Completed),
            ],
            topology.Edges);
        AssertChart(topology, "effects");
    }

    [Fact]
    public void AChildStart_IsAnEdgeToItsThenNode_NamedForTheChildAgent()
    {
        var topology = Topology("""
            [Agent("parent")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Spawn(S state) => StartChild<ChildAgent, S>(state, new S(0), then: Next.Read);

                [AgentNode]
                public NodeResult<S> Read(S state, AgentContext context) => context.Child<S>() is { } ? Complete(state) : Fail("no child");
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [Edge("Spawn", "Read", "child ChildAgent"), Edge("Read", AgentTopology.Completed), Edge("Read", AgentTopology.Failed, null)],
            topology.Edges);
        AssertChart(topology, "child");
    }

    [Fact]
    public void AWait_RunsTheSameNodeAgain_OnTheSignalAndOnItsTimeout()
    {
        var topology = Topology("""
            [Agent("waits")]
            public partial class DemoAgent
            {
                private const int Hours = 4;

                [AgentNode(Start = true)]
                public NodeResult<S> Ask(S state, AgentContext context) => context.Signal<Go>() is { } go
                    ? Next.Remind(state with { N = go.Steps })
                    : Suspend.For<Go>(state);

                [AgentNode]
                public NodeResult<S> Remind(S state, AgentContext context) => context.TimedOut
                    ? Next.Chase(state)
                    : Suspend.For<Go>(state, TimeSpan.FromDays(2));

                [AgentNode]
                public NodeResult<S> Chase(S state, AgentContext context) => context.TimedOut
                    ? Fail("no answer")
                    : state.N > 0 ? Suspend.For<Go>(state, timeout: TimeSpan.FromHours(Hours)) : Suspend.For<Go>(state, null);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [
                Edge("Ask", "Remind"), Edge("Ask", "Ask", "Go"),
                Edge("Remind", "Chase"), Edge("Remind", "Remind", "Go"), Edge("Remind", "Remind", "after 2 days"),
                Edge("Chase", AgentTopology.Failed), Edge("Chase", "Chase", "Go"), Edge("Chase", "Chase", "timeout"),
            ],
            topology.Edges);
        AssertChart(topology, "waits");
    }

    [Fact]
    public void ADelay_IsAnEdgeToItsNode_NamedForTheSpanWhenItIsAConstant()
    {
        var topology = Topology("""
            [Agent("delays")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Minutes(S state) => Delay(TimeSpan.FromMinutes(90), Next.Clock(state));

                [AgentNode]
                public NodeResult<S> Clock(S state) => Delay(new TimeSpan(1, 30, 0), Next.Computed(state));

                [AgentNode]
                public NodeResult<S> Computed(S state) => Delay(TimeSpan.FromSeconds(state.N), state.N > 3 ? Next.Instant(state) : Next.Clock(state));

                [AgentNode]
                public NodeResult<S> Instant(S state) => state.N > 0
                    ? Delay(DateTimeOffset.UnixEpoch, then: Next.Done(state))
                    : Delay(TimeSpan.FromDays(1e300), Next.Done(state));

                [AgentNode]
                public NodeResult<S> Done(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [
                Edge("Minutes", "Clock", "delay 90 minutes"), Edge("Clock", "Computed", "delay 90 minutes"),
                Edge("Computed", "Instant", "delay"), Edge("Computed", "Clock", "delay"), Edge("Instant", "Done", "delay"),
                Edge("Done", AgentTopology.Completed),
            ],
            topology.Edges);
        AssertChart(topology, "delays");
    }

    [Fact]
    public void AFanOut_ForksAtAPointToEachBranch_AndEachBranchGoesOnToTheJoin()
    {
        var topology = Topology("""
            [Agent("fan-out")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => FanOut(Next.Merge(state), ("web", Next.Search(state)), ("docs", Next.Search(state)), ("db", Next.Query(state)));

                [AgentNode]
                public NodeResult<S> Search(S state) => state.N > 0 ? Complete(state) : Fail("no hits");

                [AgentNode]
                public NodeResult<S> Query(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal([new AgentTopologyPoint { Id = "fan-out#1", Kind = AgentPointKind.Fork }], topology.Points);
        Assert.Equal(
            [
                Edge("Plan", "fan-out#1"), Edge("fan-out#1", "Search", "web"), Edge("fan-out#1", "Search", "docs"), Edge("fan-out#1", "Query", "db"),
                Edge("Merge", AgentTopology.Completed), Edge("Search", "Merge"), Edge("Query", "Merge"),
            ],
            topology.Edges);
        AssertChart(topology, "fan-out");
    }

    [Fact]
    public void ANodeThatRunsAsABranchAndOnItsOwn_KeepsItsOwnEdges_AndGoesOnToTheJoin()
    {
        var topology = Topology("""
            [Agent("fan-out-shared")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => state.N > 0 ? FanOut(then: Next.Merge(state), ("a", Next.Work(state))) : Next.Work(state);

                [AgentNode]
                public NodeResult<S> Work(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Merge(S state) => Next.Work(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [
                Edge("Plan", "fan-out#1"), Edge("fan-out#1", "Work", "a"), Edge("Plan", "Work"), Edge("Work", AgentTopology.Completed),
                Edge("Merge", "Work"), Edge("Work", "Merge"),
            ],
            topology.Edges);
    }

    [Fact]
    public void AJoinThatRunsAsABranchOfAnotherFanOut_KeepsItsOwnEdges_SinceAsTheJoinItEndsTheRun()
    {
        var topology = Topology("""
            [Agent("join-and-branch")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => state.N > 0 ? FanOut(Next.Summarize(state), ("a", Next.Search(state))) : Next.Wide(state);

                [AgentNode]
                public NodeResult<S> Wide(S state) => FanOut(Next.Done(state), ("s", Next.Summarize(state)), ("t", Next.Search(state)));

                [AgentNode]
                public NodeResult<S> Search(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Summarize(S state) => state.N > 5 ? Complete(state) : Fail("too few");

                [AgentNode]
                public NodeResult<S> Done(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Contains(Edge("Summarize", AgentTopology.Completed), topology.Edges);
        Assert.Contains(Edge("Summarize", AgentTopology.Failed), topology.Edges);
        Assert.Contains(Edge("Summarize", "Done"), topology.Edges);
        Assert.DoesNotContain(Edge("Search", AgentTopology.Completed), topology.Edges);
    }

    [Fact]
    public void ANodeOnlyABranchReturns_IsNoPlainNode_SoAsABranchItHasNoEdgesOfItsOwn()
    {
        var topology = Topology("""
            [Agent("branch-to-branch")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => FanOut(Next.Merge(state), ("a", Next.A(state)), ("b", Next.B(state)));

                [AgentNode]
                public NodeResult<S> A(S state) => state.N > 0 ? Complete(state) : Next.B(state);

                [AgentNode]
                public NodeResult<S> B(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.DoesNotContain(topology.Edges, e => e.To == AgentTopology.Completed && e.From != "Merge");
    }

    [Fact]
    public void AFanOutThatABranchReturns_NeverForks_SoItHasNoPointAndNoEdges()
    {
        var topology = Topology("""
            [Agent("nested-fan-out")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => FanOut(Next.Merge(state), ("a", Next.Inner(state)));

                [AgentNode]
                public NodeResult<S> Inner(S state) => FanOut(Next.Done(state), ("b", Next.Leaf(state)));

                [AgentNode]
                public NodeResult<S> Leaf(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Done(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(["fan-out#1"], topology.Points.Select(p => p.Id));
        Assert.Equal(
            [Edge("Plan", "fan-out#1"), Edge("fan-out#1", "Inner", "a"), Edge("Done", AgentTopology.Completed), Edge("Merge", AgentTopology.Completed), Edge("Inner", "Merge")],
            topology.Edges);
    }

    [Fact]
    public void ANodeNoEdgeEnters_StillLeadsTheRunOn_SoABranchItReturnsKeepsItsOwnEdges()
    {
        var topology = Topology("""
            [Agent("legacy-entry")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => FanOut(Next.Merge(state), ("r", Next.Review(state)));

                [AgentNode]
                public NodeResult<S> Legacy(S state) => Next.Review(state);

                [AgentNode]
                public NodeResult<S> Review(S state) => state.N > 0 ? Complete(state) : Fail("rejected");

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Contains(Edge("Legacy", "Review"), topology.Edges);
        Assert.Contains(Edge("Review", AgentTopology.Completed), topology.Edges);
        Assert.Contains(Edge("Review", AgentTopology.Failed), topology.Edges);
    }

    [Fact]
    public void APartialClass_KeepsTheRunEndsOfANodeThatANodeOutsideAnyFanOutReturns()
    {
        var topology = Topology("""
            public interface IPlanner { NodeResult<S> Plan(S state); }

            [Agent("served-fan-out")]
            public partial class DemoAgent(IPlanner planner)
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => state.N > 0 ? planner.Plan(state) : Next.Merge(state);

                [AgentNode]
                public NodeResult<S> Search(S state) => state.N > 0 ? Complete(state) : Fail("no hits");

                [AgentNode]
                public NodeResult<S> Retry(S state) => Delay(TimeSpan.FromMinutes(1), Next.Search(state));

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Equal(
            [Edge("Plan", "Merge"), Edge("Search", AgentTopology.Completed), Edge("Search", AgentTopology.Failed), Edge("Retry", "Search", "delay 1 minute"), Edge("Merge", AgentTopology.Completed)],
            topology.Edges);
    }

    [Fact]
    public void APartialClass_DropsTheRunEndsOfANodeNoReadEdgeReaches_SinceAFanOutFromAServiceCanStartIt()
    {
        var topology = Topology("""
            public interface IPlanner { NodeResult<S> Plan(S state); }

            [Agent("served-fan-out")]
            public partial class DemoAgent(IPlanner planner)
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => state.N > 0 ? planner.Plan(state) : Next.Merge(state);

                [AgentNode]
                public NodeResult<S> Search(S state) => state.N > 0 ? Complete(state) : Fail("no hits");

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Equal([Edge("Plan", "Merge"), Edge("Merge", AgentTopology.Completed)], topology.Edges);
    }

    [Fact]
    public void ABranchAnUnreadFanOutNames_HasNoEdgesOfItsOwn_EvenWhenItsCodeDoesNotOnlyEnd()
    {
        var topology = Topology("""
            [Agent("unread-branch")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => Spread(state);

                [AgentNode]
                public NodeResult<S> Search(S state) => state.N > 3 ? Complete(state) : Delay(TimeSpan.FromMinutes(1), Next.Search(state));

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);

                private static NodeResult<S> Spread(S state) => FanOut(Next.Merge(state), ("a", Next.Search(state)));
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Equal([Edge("Merge", AgentTopology.Completed)], topology.Edges);
    }

    [Fact]
    public void ANodeAMoveMapsTo_LeadsTheRunOn_SinceAParkedRunGoesOnThereOnItsOwn()
    {
        var topology = Topology("""
            [Agent("moved-branch", Version = 2)]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) => FanOut(Next.Merge(state), ("c", Next.Check(state)));

                [AgentNode(MovedFrom = ["Review"])]
                public NodeResult<S> Check(S state) => state.N > 0 ? Complete(state) : Fail("rejected");

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Contains(Edge("Check", AgentTopology.Completed), topology.Edges);
        Assert.Contains(Edge("Check", AgentTopology.Failed), topology.Edges);
        Assert.Contains(Edge("Check", "Merge"), topology.Edges);
    }

    [Theory]
    [InlineData("{ NodeResult<S> Complete(S s) => Next.Other(s); return Complete(state); }")]
    [InlineData("{ Func<S, NodeResult<S>> Complete = s => Next.Other(s); return Complete(state); }")]
    [InlineData("{ try { return Next.Other(state); } catch (Hop Next) { return Next.Other(state); } }")]
    public void ANodeThatHidesAHelperWithALocal_IsPartial_SinceTheScanReadsNamesNotSymbols(string body)
    {
        var topology = Topology($$"""
            public sealed class Hop : Exception
            {
                public NodeResult<S> Other(S state) => null!;
            }

            [Agent("hidden-helper")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) {{body}}

                [AgentNode]
                public NodeResult<S> Other(S state) => Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("default")]
    [InlineData("default(TimeSpan?)")]
    [InlineData("(TimeSpan?)null")]
    public void AWaitWithANullTimeout_HasNoTimeoutEdge(string timeout)
    {
        var topology = Topology($$"""
            [Agent("no-timeout")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Wait(S state, AgentContext context) => context.Signal<Go>() is null ? Suspend.For<Go>(state, {{timeout}}) : Complete(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal([Edge("Wait", "Wait", "Go"), Edge("Wait", AgentTopology.Completed)], topology.Edges);
    }

    [Fact]
    public void TheScanFollowsReturns_ConditionalsSwitchesAndTasks_SoAClassItReadsInFullIsComplete()
    {
        var topology = Topology("""
            [Agent("shapes")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public async Task<NodeResult<S>> Block(S state)
                {
                    await Task.Yield();
                    for (var i = 0; i < state.N; i++)
                    {
                        if (i == 3)
                        {
                            return Next.Switch(state with { N = i });
                        }
                    }
                    Func<S, S> local = s => s;
                    return state.N < 0 ? throw new InvalidOperationException("negative") : Next.Wrapped(local(state));
                }

                [AgentNode]
                public NodeResult<S> Switch(S state) => state.N switch
                {
                    0 => Next.Block(state),
                    1 => (Next.Wrapped(state))!,
                    < 0 => throw new InvalidOperationException("negative"),
                    _ => Complete(state),
                };

                [AgentNode]
                public Task<NodeResult<S>> Wrapped(S state) => state.N > 0 ? Task.FromResult(Next.Value(state)) : Task.FromResult(Fail("empty"));

                [AgentNode]
                public ValueTask<NodeResult<S>> Value(S state)
                {
                    if (state.N > 9)
                    {
                        return ValueTask.FromResult(Complete(state));
                    }
                    return new(Next.Block(state));
                }
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Complete, topology.EdgeCoverage);
        Assert.Equal(
            [
                Edge("Block", "Switch"), Edge("Block", "Wrapped"),
                Edge("Switch", "Block"), Edge("Switch", "Wrapped"), Edge("Switch", AgentTopology.Completed),
                Edge("Wrapped", "Value"), Edge("Wrapped", AgentTopology.Failed),
                Edge("Value", AgentTopology.Completed), Edge("Value", "Block"),
            ],
            topology.Edges);
    }

    [Theory]
    [InlineData("local", "{ var next = Next.B(state); return next; }")]
    [InlineData("helper-method", "=> Route(state);")]
    [InlineData("service", "=> state.N > 0 ? Next.B(state) : Router.Pick(state);")]
    [InlineData("raw-constructor", "=> new NodeResult<S>.Continue(\"B\", state);")]
    [InlineData("raw-static", "=> NodeResult<S>.Suspend.For<Go>(state);")]
    [InlineData("then-callback", "=> Effect(state, new Refund(1), then: Pick);")]
    [InlineData("then-block-lambda", "=> Effect(state, new Refund(1), then: s => { return Next.B(s); });")]
    [InlineData("delay-then", "=> Delay(TimeSpan.Zero, Route(state));")]
    [InlineData("fan-out-array", "=> FanOut(Next.B(state), new[] { (\"a\", Next.B(state)) });")]
    [InlineData("switch-arm", "=> state.N switch { 0 => Next.B(state), _ => Route(state) };")]
    [InlineData("null", "=> null!;")]
    [InlineData("qualified-next", "=> DemoAgent.Next.B(state);")]
    public void ANodeThatBuildsAResultAnotherWay_MakesTheEdgesPartial_AndKeepsTheEdgesItRead(string name, string body)
    {
        var topology = Topology($$"""
            public static class Router
            {
                public static NodeResult<S> Pick(S state) => null!;
            }

            [Agent("partial-{{name}}")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> A(S state) {{body}}

                [AgentNode]
                public NodeResult<S> B(S state) => Complete(state);

                [AgentNode]
                public NodeResult<S> Retry(S state) => Delay(TimeSpan.FromSeconds(1), Next.B(state));

                private static NodeResult<S> Route(S state) => Next.B(state);

                private static NodeResult<S> Pick(S state) => Next.B(state);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Contains(Edge("B", AgentTopology.Completed), topology.Edges);
        Assert.DoesNotContain(topology.Edges, e => e.From == "A" && e.To != "B");
        Assert.Contains(
            "    %% Partial: a node builds a result in code the topology does not read, so the chart can miss an edge from it.\n",
            topology.ToMermaid(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("=> FanOut(Next.Merge(state), [.. Enumerable.Range(0, state.N).Select(i => ($\"b{i}\", Next.Search(state)))]);", "")]
    [InlineData("=> Spread(state);", "private static NodeResult<S> Spread(S state) => FanOut(Next.Merge(state), (\"a\", Next.Search(state)));")]
    [InlineData("{ var branches = Enumerable.Range(0, state.N).Select(i => ($\"b{i}\", Next.Search(state))).ToArray(); return FanOut(Next.Merge(state), branches); }", "")]
    [InlineData("=> FanOut(Next.Merge(state), Branches(state));", "private static (string, NodeResult<S>)[] Branches(S state) => [(\"a\", Next.Search(state))];")]
    [InlineData("=> new NodeResult<S>.FanOut([(\"a\", new NodeResult<S>.Continue(nameof(Search), state))], new NodeResult<S>.Continue(nameof(Merge), state));", "")]
    public void AFanOutTheScanCannotRead_LeavesItsBranchNodesWithoutEdges_SinceABranchsResultEndsOnlyTheBranch(string plan, string helper)
    {
        var topology = Topology($$"""
            [Agent("unread-fan-out")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Plan(S state) {{plan}}

                [AgentNode]
                public NodeResult<S> Search(S state) => state.N > 0 ? Complete(state) : Fail("no hits");

                [AgentNode]
                public NodeResult<S> Merge(S state) => Complete(state);

                {{helper}}
            }
            """, "using System.Linq;\n");

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.All(topology.Edges, e => Assert.Equal(Edge("Merge", AgentTopology.Completed), e));
    }

    [Fact]
    public void APartialChart_DrawsTheEdgesItRead()
    {
        var topology = Topology("""
            [Agent("partial")]
            public partial class DemoAgent(Router router)
            {
                [AgentNode(Start = true)]
                public async Task<NodeResult<S>> Triage(S state) => state.N > 0 ? Next.Answer(state) : await router.PickAsync(state);

                [AgentNode]
                public NodeResult<S> Answer(S state) => Complete(state);
            }

            public sealed class Router
            {
                public Task<NodeResult<S>> PickAsync(S state) => Task.FromResult<NodeResult<S>>(null!);
            }
            """);

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Equal([Edge("Triage", "Answer"), Edge("Answer", AgentTopology.Completed)], topology.Edges);
        AssertChart(topology, "partial");
    }

    [Fact]
    public void AMovedNode_HasEdgesUnderItsCurrentName_AndItsOldNamesAreNoPosition()
    {
        var topology = Topology("""
            [Agent("press-release", Version = 2)]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Write(S s) => Next.Approve(s);

                [AgentNode(MovedFrom = ["Review", "Edit"])]
                public NodeResult<S> Approve(S s) => s.N > 0 ? Next.Publish(s) : Next.Write(s);

                [AgentNode(MovedFrom = ["Ship"])]
                public NodeResult<S> Publish(S s) => Complete(s);
            }
            """);

        Assert.Equal(["Approve", "Publish", "Write"], topology.Positions.Select(p => p.Id));
        Assert.Equal(
            [Edge("Write", "Approve"), Edge("Approve", "Publish"), Edge("Approve", "Write"), Edge("Publish", AgentTopology.Completed)],
            topology.Edges);
        Assert.DoesNotContain(topology.Edges, e => e.From is "Review" or "Edit" or "Ship" || e.To is "Review" or "Edit" or "Ship");
        AssertChart(topology, "moved");
    }

    [Fact]
    public void AnEditThatKeepsTheEdges_LeavesTheAgentsOutputCached_AndAnEditThatChangesOneRegeneratesIt()
    {
        const string agent = """
            [Agent("incremental")]
            public partial class DemoAgent
            {
                [AgentNode(Start = true)]
                public NodeResult<S> First(S state) => Next.Second(state with { N = 1 });

                [AgentNode]
                public NodeResult<S> Second(S state) => Complete(state);
            }
            """;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = Compile(Usings + agent, parseOptions);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AgentGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);

        var sameEdges = Reasons(driver.RunGenerators(Edit(compilation, "N = 1", "N = 2")));
        var newEdge = Reasons(driver.RunGenerators(Edit(compilation, "Next.Second(state with { N = 1 })", "state.N > 0 ? Next.Second(state) : Fail(\"none\")")));

        Assert.All(sameEdges, reason => Assert.True(reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, $"{reason}"));
        Assert.Contains(IncrementalStepRunReason.Modified, newEdge);

        Compilation Edit(Compilation original, string from, string to)
            => original.ReplaceSyntaxTree(original.SyntaxTrees.Single(), CSharpSyntaxTree.ParseText((Usings + agent).Replace(from, to, StringComparison.Ordinal), parseOptions));

        static IReadOnlyList<IncrementalStepRunReason> Reasons(GeneratorDriver run)
            => [.. run.GetRunResult().Results[0].TrackedOutputSteps.SelectMany(step => step.Value).SelectMany(step => step.Outputs).Select(output => output.Reason)];
    }

    [Fact]
    public void AgainstABackWaveProThatTakesNoEdges_TheDefinitionHasNone_AndStillCompiles()
    {
        const string olderPro = """
            namespace BackWave.Pro.Agents
            {
                using System;
                using System.Collections.Generic;
                using System.Threading.Tasks;

                [AttributeUsage(AttributeTargets.Class)] public sealed class AgentAttribute(string name) : Attribute { public string Name => name; public int Version { get; set; } = 1; public string[]? Requires { get; set; } }
                [AttributeUsage(AttributeTargets.Method)] public sealed class AgentNodeAttribute : Attribute { public bool Start { get; set; } public string[]? MovedFrom { get; set; } }
                public interface IAgent { static abstract AgentDefinition Definition { get; } }
                public interface IAgent<TState> : IAgent;
                public interface IAgentSignal { static abstract string SignalName { get; } }
                public interface IEffectContract { static abstract string EffectName { get; } }
                public sealed class AgentContext;
                public sealed class Proposal;
                public sealed class ScopeAttributes;
                public delegate ValueTask<NodeResult<TState>> AgentNode<TState>(IServiceProvider services, TState state, AgentContext context);
                public abstract class AgentDefinition;
                public sealed class AgentDefinition<TState>(
                    string name, int version, string startNode, IReadOnlyDictionary<string, AgentNode<TState>> nodes, IReadOnlyList<string>? capabilities = null,
                    IReadOnlyDictionary<string, string>? moved = null) : AgentDefinition;
                public abstract class NodeResult<TState>
                {
                    public sealed class Continue(string node, TState state) : NodeResult<TState>;
                    public sealed class Complete(TState state) : NodeResult<TState>;
                    public sealed class Fail(string reason) : NodeResult<TState>;
                    public sealed class FanOut(IEnumerable<(string Name, Continue Start)> branches, Continue then) : NodeResult<TState>;
                    public sealed class Delay : NodeResult<TState> { public Delay(TimeSpan delay, Continue then) { } public Delay(DateTimeOffset until, Continue then) { } }
                    public sealed class Suspend : NodeResult<TState> { public static Suspend For<TSignal>(TState state, TimeSpan? timeout = null) where TSignal : class, IAgentSignal => new(); }
                    public sealed class Effect : NodeResult<TState>
                    {
                        public static Effect Propose<TEffect>(TEffect effect, Continue then) where TEffect : class, IEffectContract => new();
                        public static Effect Propose(Proposal proposal, Continue then) => new();
                    }
                    public sealed class StartChild : NodeResult<TState>
                    {
                        public static StartChild Of<TChild, TChildState>(TChildState state, Continue then, ScopeAttributes? attributes = null) where TChild : IAgent<TChildState> => new();
                    }
                }
            }

            namespace Demo
            {
                using BackWave.Pro.Agents;

                public sealed record S(int N);

                [Agent("older-pro")]
                public partial class DemoAgent
                {
                    [AgentNode(Start = true)]
                    public NodeResult<S> First(S state) => Next.Second(state);

                    [AgentNode]
                    public NodeResult<S> Second(S state) => Complete(state);
                }
            }
            """;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "OlderPro",
            [CSharpSyntaxTree.ParseText(olderPro, parseOptions)],
            GeneratorHarness.MetadataReferences.Where(r => !r.Display!.EndsWith("BackWave.Pro.dll", StringComparison.Ordinal)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new AgentGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain("edgeCoverage", Assert.Single(driver.GetRunResult().GeneratedTrees).ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(15_000L)]
    [InlineData(20_000L)]
    [InlineData(10_000_000L)]
    [InlineData(54_000_000_000L)]
    [InlineData(864_000_000_000L)]
    [InlineData(1_296_000_000_000L)]
    public void AClassDelay_IsLabeledLikeAGraphDelayOfTheSameSpan(long ticks)
    {
        var span = TimeSpan.FromTicks(ticks);
        var graph = AgentGraph<Waited>.Create("delay-parity").Then<Pass>().Delay(span).Then<Pass>(name: "after").Build();

        var label = Assert.Single(graph.Topology.Edges, e => e.Label?.StartsWith("delay", StringComparison.Ordinal) == true).Label;

        Assert.Equal(label, $"delay {AgentEdgeScan.Describe(span)}");
    }

    public sealed record Waited(int N);

    public sealed class Pass : IAgentStep<Waited>
    {
        public ValueTask<Waited> RunAsync(Waited state, AgentContext context) => ValueTask.FromResult(state);
    }

    private static AgentTopologyEdge Edge(string from, string to, string? label = null) => new() { From = from, To = to, Label = label };

    private static AgentTopology Topology(string agent, string usings = "")
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        CSharpGeneratorDriver.Create([new AgentGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(Compile(usings + Usings + agent, parseOptions), out var output, out var generatorDiagnostics);
        Assert.Empty(generatorDiagnostics);

        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        image.Position = 0;
        var assembly = new AssemblyLoadContext(nameof(AgentDeclaredEdgesTests), isCollectible: true).LoadFromStream(image);
        var definition = (AgentDefinition)assembly.GetType("Demo.DemoAgent", throwOnError: true)!
            .GetProperty("Definition", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        return definition.Topology;
    }

    private static CSharpCompilation Compile(string source, CSharpParseOptions parseOptions) => CSharpCompilation.Create(
        "AgentDeclaredEdges",
        [CSharpSyntaxTree.ParseText(source, parseOptions)],
        GeneratorHarness.MetadataReferences,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static void AssertChart(AgentTopology topology, string name, [CallerFilePath] string sourceFile = "")
    {
        var chart = topology.ToMermaid();
        if (Environment.GetEnvironmentVariable("BACKWAVE_UPDATE_SNAPSHOTS") == "1")
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(sourceFile)!, "Snapshots", "Agents", $"{name}.mmd"), chart);
            return;
        }
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Snapshots", "Agents", $"{name}.mmd")).ReplaceLineEndings("\n"), chart);
    }
}
