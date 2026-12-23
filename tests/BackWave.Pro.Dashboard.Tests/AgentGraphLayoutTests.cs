using System.Globalization;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentGraphLayoutTests
{
    private static readonly string[] Names =
        ["research", "refund", "quarantined", "failed", "child", "delay", "paused", "survey", "skip", "rows", "across", "deepskip", "twin", "budget", "kinds", "declined", "ends"];

    public static TheoryData<string> Runs => [.. Names];

    public static TheoryData<string> RunsWithASlotThatAddsNoEdge => ["research", "refund", "quarantined", "failed", "child", "delay", "paused", "survey"];

    [Fact]
    public void TheResearchLoop_PlacesEachNodeInItsColumn_WithTheNodeAndGatePitches()
    {
        var layout = AgentGraph.Layout(Fixtures.Research().Graph());

        Assert.Equal(
            [("start", 30d), ("node:Plan", 150), ("node:Search", 385), ("node:Evaluate", 620), ("node:Draft", 855), ("gate:publish-article", 1020),
                ("node:Publish", 1185), ("end", 1320)],
            layout.Nodes.Select(n => (n.Node.Key.Id, n.CenterX)));
        Assert.Single(layout.Nodes.Select(n => n.CenterY).Distinct());
        Assert.Equal((150d, 58d), Size(layout, "node:Plan"));
        Assert.Equal((44d, 44d), Size(layout, "gate:publish-article"));
        Assert.Equal((28d, 28d), Size(layout, "start"));
    }

    [Fact]
    public void TheLoopBackFromEvaluateToSearch_IsABackEdge_DrawnAsAnArcAboveBothNodes()
    {
        var layout = AgentGraph.Layout(Fixtures.Research().Graph());

        var back = Assert.Single(layout.Edges, e => e.Back);
        Assert.Equal(("node:Evaluate", "node:Search"), (back.Edge.From.Id, back.Edge.To.Id));
        var top = Math.Min(Node(layout, "node:Evaluate").Y, Node(layout, "node:Search").Y);
        Assert.All(Points(back.Path), p => Assert.True(p.Y <= top, $"{back.Path} dips below the nodes' top {top}"));
        Assert.True(back.LabelY < top);
        Assert.Contains(" C ", back.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void ABackEdgesLabel_SitsAboveItsArc_ClearOfTheLine_AndInsideTheCanvas()
    {
        var checkedLabels = 0;
        foreach (var name in Names)
        {
            var layout = AgentGraph.Layout(Scenario(name).Graph());
            foreach (var edge in layout.Edges.Where(e => e.Back && e.Edge.Label.Length > 0))
            {
                checkedLabels++;
                var half = edge.Edge.Label.Length * 6.3 / 2;
                var (left, right, top, bottom) = (edge.LabelX - half, edge.LabelX + half, edge.LabelY - 10.5, edge.LabelY + 3);
                Assert.True(left >= 0 && right <= layout.Width && top >= 0, $"'{edge.Edge.Label}' leaves the canvas in {name}");
                Assert.All(Trace(edge.Path), p => Assert.False(
                    p.X >= left && p.X <= right && p.Y >= top - 1 && p.Y <= bottom + 1,
                    $"the arc {edge.Path} crosses '{edge.Edge.Label}' at ({p.X:0.#}, {p.Y:0.#}) in {name}"));
            }
        }
        Assert.True(checkedLabels >= 2);
        var across = AgentGraph.Layout(Scenario("rows").Graph()).Edges.Single(e => e.Back && e.Edge.Label.Length > 0);
        Assert.Equal(("node:Explode", "node:Plan"), (across.Edge.From.Id, across.Edge.To.Id));
    }

    [Fact]
    public void NeighboursInOneRow_AreJoinedByAStraightLine_FromRightEdgeToLeftEdge()
    {
        var layout = AgentGraph.Layout(Fixtures.Research().Graph());

        var edge = layout.Edges.Single(e => e.Edge.From.Id == "node:Evaluate" && e.Edge.To.Id == "node:Draft");
        Assert.Equal("M 695 120 L 780 120", edge.Path);
        Assert.Equal((737.5, 110d), (edge.LabelX, edge.LabelY));
    }

    [Fact]
    public void NodesInOneColumn_StackInRows_InTheOrderTheRunFirstReachedThem()
    {
        var layout = AgentGraph.Layout(Fixtures.Survey().Graph());

        var search = Node(layout, "node:Search");
        var explode = Node(layout, "node:Explode");
        Assert.Equal(search.CenterX, explode.CenterX);
        Assert.Equal(130, explode.CenterY - search.CenterY);
        var cross = layout.Edges.Single(e => e.Edge.From.Id == "node:Plan" && e.Edge.To.Id == "node:Explode");
        Assert.Contains(" C ", cross.Path, StringComparison.Ordinal);
        Assert.Equal(Node(layout, "node:Plan").CenterX + 235, search.CenterX);
    }

    [Fact]
    public void ASelfLoop_IsDrawnAboveItsNode_AndAddsNoColumn()
    {
        var layout = AgentGraph.Layout(Fixtures.DelayLoop().Graph());

        var check = Node(layout, "node:Check");
        var loop = Assert.Single(layout.Edges, e => e.Edge.From == e.Edge.To);
        Assert.All(Points(loop.Path), p => Assert.True(p.Y <= check.Y));
        Assert.False(loop.Back);
        Assert.Equal(["start", "node:Check"], layout.Nodes.Select(n => n.Node.Key.Id));
        Assert.Equal(150, check.CenterX);
    }

    [Fact]
    public void AnEdgeThatSkipsOverANodeOfItsRow_IsDrawnBelowTheRow()
    {
        var layout = AgentGraph.Layout(Skip().Graph());

        var skip = layout.Edges.Single(e => e.Edge.From.Id == "node:Plan" && e.Edge.To.Id == "node:Report");
        var bottom = Node(layout, "node:Search").Y + 58;
        Assert.All(Points(skip.Path), p => Assert.True(p.Y >= bottom));
        Assert.True(skip.LabelY > bottom);
        Assert.True(layout.Height >= skip.LabelY);
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void TheCanvas_EndsWhereItsRightmostNodeEdgeOrLabelEnds(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        var right = layout.Nodes.Select(n => n.Node.Key is GraphKey.Start or GraphKey.End
                ? Math.Max(n.X + n.Width, n.CenterX + AgentGraph.TerminalLabelWidth / 2)
                : n.X + n.Width)
            .Concat(layout.Nodes.Select(Overhang).Where(box => box is not null).Select(box => box!.Value.Right))
            .Concat(layout.Edges.SelectMany(e => Points(e.Path)).Select(p => p.X))
            .Concat(layout.Edges.Select(e => e.LabelX + e.Edge.Label.Length * 6.3 / 2))
            .Max();
        Assert.True(layout.Width - right < 1, $"{layout.Width - right:0.#} px of empty canvas past the rightmost content");
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void NoTwoNodesOverlap_AndEveryNodeEdgeAndLabelFitsTheCanvas(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var a in layout.Nodes)
        {
            Assert.True(a.X >= 0 && a.Y >= 0 && a.X + a.Width <= layout.Width && a.Y + a.Height <= layout.Height, $"{a.Node.Key.Id} leaves the canvas");
            if (Overhang(a) is { } box)
            {
                Assert.True(
                    box.Left >= 0 && box.Top >= 0 && box.Right <= layout.Width && box.Bottom <= layout.Height,
                    $"the caption or visit count of {a.Node.Key.Id} leaves the {layout.Width} by {layout.Height} canvas in {name}");
            }
            foreach (var b in layout.Nodes.Where(b => b != a))
            {
                var apart = a.X + a.Width <= b.X || b.X + b.Width <= a.X || a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y;
                Assert.True(apart, $"{a.Node.Key.Id} overlaps {b.Node.Key.Id}");
            }
        }
        foreach (var edge in layout.Edges)
        {
            Assert.All(Points(edge.Path), p => Assert.True(p.X >= 0 && p.Y >= 0 && p.X <= layout.Width && p.Y <= layout.Height, $"{edge.Path} leaves the canvas"));
            var half = edge.Edge.Label.Length * 6.3 / 2;
            Assert.True(
                edge.Edge.Label.Length == 0 || (edge.LabelX - half >= 0 && edge.LabelX + half <= layout.Width && edge.LabelY - 10.5 >= 0 && edge.LabelY + 3 <= layout.Height),
                $"'{edge.Edge.Label}' leaves the canvas");
        }
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void NoEdge_PassesThroughANodeOtherThanItsEnds(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var edge in layout.Edges)
        {
            foreach (var node in layout.Nodes.Where(n => n.Node.Key != edge.Edge.From && n.Node.Key != edge.Edge.To))
            {
                Assert.All(Trace(edge.Path), p => Assert.False(
                    p.X > node.X + 0.5 && p.X < node.X + node.Width - 0.5 && p.Y > node.Y + 0.5 && p.Y < node.Y + node.Height - 0.5,
                    $"{edge.Edge.From.Id}>{edge.Edge.To.Id} passes through {node.Node.Key.Id} at ({p.X:0.#}, {p.Y:0.#}) in {name}"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void NoEdge_PassesThroughAGateCaption(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var gate in layout.Nodes.Where(n => n.Node.Key is GraphKey.Gate))
        {
            var box = Overhang(gate)!.Value;
            foreach (var edge in layout.Edges)
            {
                Assert.All(Trace(edge.Path), p => Assert.False(
                    p.X > box.Left && p.X < box.Right && p.Y > box.Top && p.Y < box.Bottom,
                    $"{edge.Edge.From.Id}>{edge.Edge.To.Id} passes through the caption of {gate.Node.Key.Id} at ({p.X:0.#}, {p.Y:0.#}) in {name}"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void NoEdge_PassesThroughTheStartOrEndLabel(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var terminal in layout.Nodes.Where(n => n.Node.Key is GraphKey.Start or GraphKey.End))
        {
            var box = Overhang(terminal)!.Value;
            foreach (var edge in layout.Edges)
            {
                Assert.All(Trace(edge.Path), p => Assert.False(
                    p.X > box.Left && p.X < box.Right && p.Y > box.Top && p.Y < box.Bottom,
                    $"{edge.Edge.From.Id}>{edge.Edge.To.Id} passes through the label of {terminal.Node.Key.Id} at ({p.X:0.#}, {p.Y:0.#}) in {name}"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void EdgesBetweenTheSameNodes_AreDrawnApart_AndNoEdgeCrossesAnotherEdgesLabel(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var pair in layout.Edges.GroupBy(e => (e.Edge.From, e.Edge.To)).Where(g => g.Count() > 1))
        {
            Assert.Equal(pair.Count(), pair.Select(e => e.Path).Distinct().Count());
        }
        foreach (var labelled in layout.Edges.Where(e => e.Edge.Label.Length > 0))
        {
            var half = labelled.Edge.Label.Length * 6.3 / 2;
            var (left, right, top, bottom) = (labelled.LabelX - half, labelled.LabelX + half, labelled.LabelY - 10.5, labelled.LabelY + 3);
            foreach (var other in layout.Edges.Where(e => e != labelled))
            {
                Assert.All(Trace(other.Path), p => Assert.False(
                    p.X > left && p.X < right && p.Y > top && p.Y < bottom,
                    $"{other.Edge.From.Id}>{other.Edge.To.Id} {other.Edge.Kind} crosses '{labelled.Edge.Label}' at ({p.X:0.#}, {p.Y:0.#}) in {name}"));
            }
        }
    }

    [Fact]
    public void APendingApprovalEdge_BesideAnEdgeTheRunTook_IsDrawnApartFromIt()
    {
        var layout = AgentGraph.Layout(Scenario("twin").Graph());

        var pair = layout.Edges.Where(e => e.Edge.From.Id == "gate:issue-refund" && e.Edge.To.Id == "node:Notify").ToList();
        Assert.Equal([GraphEdgeKind.Next, GraphEdgeKind.Pending], pair.Select(e => e.Edge.Kind));
        Assert.NotEqual(pair[0].Path, pair[1].Path);
        Assert.NotEqual((pair[0].LabelX, pair[0].LabelY), (pair[1].LabelX, pair[1].LabelY));
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void EachStraightEdgesLabel_FitsTheGapBetweenItsNodes(string name)
    {
        var layout = AgentGraph.Layout(Scenario(name).Graph());

        foreach (var edge in layout.Edges.Where(e => e.Edge.Label.Length > 0 && Points(e.Path).Count() == 2))
        {
            var ends = Points(edge.Path).ToList();
            Assert.True(ends[1].X - ends[0].X >= edge.Edge.Label.Length * 6.3, $"'{edge.Edge.Label}' does not fit {edge.Path}");
        }
    }

    [Fact]
    public void AGateWhoseEdgeWaitsOnApproval_StandsFarEnoughFromTheNextNode_ForItsLabel()
    {
        var layout = AgentGraph.Layout(Fixtures.Refund().Graph());

        Assert.True(Node(layout, "node:Notify").CenterX - Node(layout, "gate:issue-refund").CenterX > 165);
        Assert.Equal(165, Node(layout, "gate:issue-refund").CenterX - Node(layout, "node:ProposeRefund").CenterX);
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void TheSameRun_LaysOutByteForByteTheSame(string name)
    {
        Assert.Equal(Dump(AgentGraph.Layout(Scenario(name).Graph())), Dump(AgentGraph.Layout(Scenario(name).Graph())));
    }

    [Theory]
    [MemberData(nameof(RunsWithASlotThatAddsNoEdge))]
    public void ALaterSlotThatAddsNoEdge_MovesNoNodeTheRunHadReached(string name)
    {
        var scenario = Scenario(name);
        var checkedPrefixes = 0;
        for (var count = 1; count < scenario.Slots.Count; count++)
        {
            var before = AgentGraph.Observe(scenario.StartNode, scenario.Nodes, scenario.Slots.Take(count).ToList(), scenario.Run);
            var after = AgentGraph.Observe(scenario.StartNode, scenario.Nodes, scenario.Slots.Take(count + 1).ToList(), scenario.Run);
            if (!before.Edges.Select(e => (e.From, e.To)).SequenceEqual(after.Edges.Select(e => (e.From, e.To))))
            {
                continue;
            }
            checkedPrefixes++;
            var was = AgentGraph.Layout(before).Nodes.ToDictionary(n => n.Node.Key, n => (n.X, n.Y));
            var now = AgentGraph.Layout(after).Nodes.ToDictionary(n => n.Node.Key, n => (n.X, n.Y));
            Assert.All(was, p => Assert.Equal(p.Value, now[p.Key]));
        }
        Assert.True(checkedPrefixes > 0);
    }

    private static Scenario Scenario(string name) => name switch
    {
        "research" => Fixtures.Research(),
        "refund" => Fixtures.Refund(),
        "quarantined" => Fixtures.Quarantined(),
        "failed" => Fixtures.Failed(),
        "child" => Fixtures.Child(),
        "delay" => Fixtures.DelayLoop(),
        "paused" => Fixtures.Paused(),
        "survey" => Fixtures.Survey(),
        "rows" => BackAcrossRows(),
        "across" => Across(),
        "deepskip" => DeepSkip(),
        "twin" => Fixtures.RefundAgain(),
        "budget" => BudgetHeld(),
        "kinds" => Fixtures.MixedKinds(),
        "declined" => Declined(),
        "ends" => EndsFromEveryColumn(),
        _ => Skip(),
    };

    private static Scenario Skip()
    {
        var chain = new SlotChain();
        chain.Node("Plan", new Decide.Continue("Search"));
        chain.Node("Search", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Continue("Plan"));
        chain.Node("Plan", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Complete());
        return new Scenario("Plan", ["Plan", "Report", "Search"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static Scenario Declined()
    {
        var chain = new SlotChain();
        chain.Node("Plan", new Decide.Continue("Search"));
        chain.Node("Search", new Decide.Continue("Evaluate"));
        chain.Node("Evaluate", new Decide.Continue("Search"));
        chain.Node("Search", new Decide.Complete());
        return new Scenario("Plan", ["Evaluate", "Plan", "Search"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static Scenario EndsFromEveryColumn()
    {
        var chain = new SlotChain();
        chain.Node("Plan", new Decide.Continue("Search"));
        chain.Node("Search", new Decide.Continue("Evaluate"));
        chain.Node("Evaluate", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Continue("Plan"));
        chain.Node("Plan", new Decide.Fail("no sources"));
        chain.Node("Search", new Decide.Complete());
        chain.Node("Evaluate", new Decide.Fail("rejected"));
        chain.Node("Report", new Decide.Complete());
        return new Scenario("Plan", ["Evaluate", "Plan", "Report", "Search"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static Scenario BudgetHeld()
    {
        var chain = new SlotChain();
        chain.Node("Draft", new Decide.Continue("Review"));
        chain.Node("Review", new Decide.Continue("Draft"));
        chain.Node("Draft", new Decide.Propose("publish-article", "Publish"));
        chain.Governed("publish-article", new Decide.Hold(AgentWaitReason.BudgetExhausted, null));
        var held = chain.Governed("publish-article", null, AgentSlotStatus.Queued);
        var wait = new AgentWait(AgentWaitReason.BudgetExhausted, null) { ExecutionId = held.ExecutionId };
        return new Scenario("Draft", ["Draft", "Publish", "Review"], Fixtures.Run(chain, AgentRunStatus.Waiting, wait), chain.Slots, chain.Clock);
    }

    private static Scenario BackAcrossRows()
    {
        var chain = new SlotChain();
        chain.Node("Plan", new Decide.Continue("Search"));
        chain.Node("Search", new Decide.Continue("Plan"));
        chain.Node("Plan", new Decide.Continue("Explode"));
        chain.Node("Explode", new Decide.Delay(chain.Clock.AddMinutes(5), "Plan"));
        chain.Node("Plan", new Decide.Complete());
        return new Scenario("Plan", ["Explode", "Plan", "Search"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static Scenario Across()
    {
        var chain = new SlotChain();
        chain.Node("A", new Decide.Continue("B"));
        chain.Node("B", new Decide.Continue("C"));
        chain.Node("C", new Decide.Continue("A"));
        chain.Node("A", new Decide.Continue("D"));
        chain.Node("D", new Decide.Continue("E"));
        chain.Node("E", new Decide.Continue("A"));
        chain.Node("A", new Decide.Continue("E"));
        chain.Node("E", new Decide.Complete());
        return new Scenario("A", ["A", "B", "C", "D", "E"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static Scenario DeepSkip()
    {
        var chain = new SlotChain();
        string[] path = ["Plan", "Search", "Read", "Rank", "Draft", "Report"];
        for (var i = 0; i + 1 < path.Length; i++)
        {
            chain.Node(path[i], new Decide.Continue(path[i + 1]));
        }
        chain.Node("Report", new Decide.Continue("Plan"));
        chain.Node("Plan", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Continue("Plan"));
        chain.Node("Plan", new Decide.Continue("Check"));
        chain.Node("Check", new Decide.Complete());
        return new Scenario("Plan", [.. path, "Check"], Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    private static IEnumerable<(double X, double Y)> Trace(string path)
    {
        var tokens = Token().Matches(path).Select(m => m.Value).ToList();
        var at = (X: 0d, Y: 0d);
        var i = 0;
        while (i < tokens.Count)
        {
            var command = tokens[i++];
            var count = command switch { "M" or "L" => 1, "Q" => 2, "C" => 3, _ => throw new FormatException(path) };
            var points = Enumerable.Range(0, count).Select(k => (X: Num(tokens[i + 2 * k]), Y: Num(tokens[i + 2 * k + 1]))).ToList();
            i += 2 * count;
            if (command == "M")
            {
                at = points[0];
                yield return at;
                continue;
            }
            List<(double X, double Y)> control = [at, .. points];
            for (var step = 1; step <= 100; step++)
            {
                yield return Bezier(control, step / 100d);
            }
            at = points[^1];
        }

        static double Num(string value) => double.Parse(value, CultureInfo.InvariantCulture);

        static (double X, double Y) Bezier(List<(double X, double Y)> p, double t)
        {
            while (p.Count > 1)
            {
                p = [.. p.Zip(p.Skip(1), (a, b) => (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t))];
            }
            return p[0];
        }
    }

    private static (double Left, double Top, double Right, double Bottom)? Overhang(PlacedNode node) => node.Node switch
    {
        { Key: GraphKey.Gate } => (
            node.CenterX - AgentGraph.GateCaptionHalfWidth, node.Y + node.Height + AgentGraph.GateCaptionGap,
            node.CenterX + AgentGraph.GateCaptionHalfWidth, node.Y + node.Height + AgentGraph.GateCaptionGap + AgentGraph.GateCaptionHeight),
        { Key: GraphKey.Start or GraphKey.End } => (
            node.CenterX - AgentGraph.TerminalLabelWidth / 2, AgentGraph.TerminalLabelTop(node),
            node.CenterX + AgentGraph.TerminalLabelWidth / 2, AgentGraph.TerminalLabelTop(node) + AgentGraph.TerminalLabelHeight),
        { Key: GraphKey.Node, Visits: > 1 } => (node.X, node.Y - 10, node.X + node.Width + 10, node.Y + node.Height),
        _ => null,
    };

    private static PlacedNode Node(AgentGraphLayout layout, string id) => layout.Nodes.Single(n => n.Node.Key.Id == id);

    private static (double, double) Size(AgentGraphLayout layout, string id) => (Node(layout, id).Width, Node(layout, id).Height);

    private static IEnumerable<(double X, double Y)> Points(string path)
    {
        var numbers = Number().Matches(path).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        for (var i = 0; i + 1 < numbers.Count; i += 2)
        {
            yield return (numbers[i], numbers[i + 1]);
        }
    }

    private static string Dump(AgentGraphLayout layout) => string.Join(
        "\n",
        [
            $"{layout.Width} {layout.Height}",
            .. layout.Nodes.Select(n => $"{n.Node.Key.Id} {n.X} {n.Y} {n.Width} {n.Height} {n.Node.State} {n.Node.Visits}"),
            .. layout.Edges.Select(e => $"{e.Edge.From.Id}>{e.Edge.To.Id} {e.Path} {e.LabelX} {e.LabelY} {e.Back} {e.Edge.Label}"),
        ]);

    [GeneratedRegex(@"-?\d+(\.\d+)?")]
    private static partial Regex Number();

    [GeneratedRegex(@"[MLQC]|-?\d+(\.\d+)?")]
    private static partial Regex Token();
}
