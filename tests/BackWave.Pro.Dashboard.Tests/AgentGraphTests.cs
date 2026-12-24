using System.Globalization;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentGraphTests
{
    [Fact]
    public void AGraphKeysId_ReadsBackAsTheSameKey_AndANodeNamedStart_IsNotTheStartTerminal()
    {
        GraphKey[] keys = [new GraphKey.Start(), new GraphKey.End(), new GraphKey.Node("Plan"), new GraphKey.Gate("publish-article"), new GraphKey.Node("START")];

        Assert.Equal(keys, keys.Select(k => GraphKey.Parse(k.Id)));
        Assert.Equal(["start", "end", "node:Plan", "gate:publish-article", "node:START"], keys.Select(k => k.Id));
        Assert.NotEqual(GraphKey.Parse("start"), GraphKey.Parse("node:START"));
        Assert.NotEqual<GraphKey?>(new GraphKey.Node("refund"), new GraphKey.Gate("refund"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("START")]
    [InlineData("Plan")]
    [InlineData("node:")]
    [InlineData("gate:")]
    [InlineData("edge:Plan")]
    [InlineData("Node:Plan")]
    public void AMalformedKey_ParsesAsNull(string? id) => Assert.Null(GraphKey.Parse(id));

    [Fact]
    public void TheResearchLoop_ShowsEachObservedEdge_WithItsCountAndLabel()
    {
        var graph = Fixtures.Research().Graph();

        Assert.Equal(
            [
                ("start", "node:Plan", GraphEdgeKind.Start, ""),
                ("node:Plan", "node:Search", GraphEdgeKind.FanOut, "fan-out ×3"),
                ("node:Search", "node:Evaluate", GraphEdgeKind.Join, "join · 6"),
                ("node:Evaluate", "node:Search", GraphEdgeKind.FanOut, "fan-out ×3"),
                ("node:Evaluate", "node:Draft", GraphEdgeKind.Next, ""),
                ("node:Draft", "gate:publish-article", GraphEdgeKind.Effect, ""),
                ("gate:publish-article", "node:Publish", GraphEdgeKind.Next, ""),
                ("node:Publish", "end", GraphEdgeKind.End, ""),
            ],
            graph.Edges.Select(e => (e.From.Id, e.To.Id, e.Kind, e.Label)));
        Assert.Equal(3, graph.Edges.Single(e => e.Kind == GraphEdgeKind.FanOut && e.From.Id == "node:Plan").FanOut);
    }

    [Fact]
    public void TheResearchLoop_CountsVisitsAndFailures_PerNode_AndListsTheNodeItNeverReached()
    {
        var graph = Fixtures.Research().Graph();

        Assert.Equal(
            [
                ("start", GraphNodeState.Succeeded, 0, 0),
                ("node:Plan", GraphNodeState.Succeeded, 1, 0),
                ("node:Search", GraphNodeState.Succeeded, 6, 1),
                ("node:Evaluate", GraphNodeState.Succeeded, 2, 0),
                ("node:Draft", GraphNodeState.Succeeded, 1, 0),
                ("gate:publish-article", GraphNodeState.Succeeded, 1, 0),
                ("node:Publish", GraphNodeState.Succeeded, 1, 0),
                ("end", GraphNodeState.Succeeded, 0, 0),
            ],
            graph.Nodes.Select(n => (n.Key.Id, n.State, n.Visits, n.Failures)));
        Assert.Equal(["AskScope"], graph.NotVisited);
        Assert.Equal("approved", graph.Nodes.Single(n => n.Key is GraphKey.Gate).Caption);
        Assert.Null(graph.Current);
        Assert.DoesNotContain(graph.Nodes, n => n.Current);
    }

    [Fact]
    public void ARefundThatWaitsForApproval_DrawsThePendingEdgeOutOfTheGate_AndShowsTheNodeAfterItUnvisited()
    {
        var graph = Fixtures.Refund().Graph();

        var pending = graph.Edges.Single(e => e.From.Id == "gate:issue-refund");
        Assert.Equal(("node:Notify", GraphEdgeKind.Pending, "on approval"), (pending.To.Id, pending.Kind, pending.Label));
        var gate = graph.Nodes.Single(n => n.Key.Id == "gate:issue-refund");
        Assert.Equal((GraphNodeState.Waiting, true, "needs approval", 1), (gate.State, gate.Current, gate.Caption, gate.Visits));
        var notify = graph.Nodes.Single(n => n.Key.Id == "node:Notify");
        Assert.Equal((GraphNodeState.Unvisited, 0), (notify.State, notify.Visits));
        Assert.Equal(["Close"], graph.NotVisited);
        Assert.DoesNotContain(graph.Nodes, n => n.Key is GraphKey.End);
        Assert.Equal(new GraphKey.Gate("issue-refund"), graph.Current);
    }

    [Fact]
    public void AnApprovalAskedAgain_KeepsItsPendingEdgeApartFromTheEdgeTheRunTookBefore()
    {
        var graph = Fixtures.RefundAgain().Graph();

        Assert.Equal(
            [(GraphEdgeKind.Next, 1, ""), (GraphEdgeKind.Pending, 1, "on approval")],
            graph.Edges.Where(e => e.From.Id == "gate:issue-refund" && e.To.Id == "node:Notify").Select(e => (e.Kind, e.Count, e.Label)));
    }

    [Fact]
    public void AQuarantinedRunThatWaitsForASignal_HoldsItsCurrentNode_WithTheQuarantineBadge()
    {
        var graph = Fixtures.Quarantined().Graph();

        var ask = graph.Nodes.Single(n => n.Key.Id == "node:AskScope");
        Assert.Equal((GraphNodeState.Held, true, HoldBadge.Quarantined), (ask.State, ask.Current, ask.Hold));
        Assert.Contains(graph.Edges, e => e.From.Id == "node:AskScope" && e.To.Id == "node:AskScope" && e is { Kind: GraphEdgeKind.Signal, Label: "suspend · signal" });
        Assert.All(graph.Nodes.Where(n => n.Key.Id != "node:AskScope"), n => Assert.Null(n.Hold));
        Assert.Equal(["Draft", "Publish"], graph.NotVisited);
    }

    [Fact]
    public void ARunPausedByADisable_HoldsItsCurrentNode_WithThePauseBadge()
    {
        var graph = Fixtures.Paused().Graph();

        var lookup = graph.Nodes.Single(n => n.Key.Id == "node:LookupOrder");
        Assert.Equal((GraphNodeState.Held, true, HoldBadge.Paused, 1), (lookup.State, lookup.Current, lookup.Hold, lookup.Visits));
    }

    [Fact]
    public void AFailedRun_ShowsTheDeadLetteredNodeFailed_WithItsFailureCount_AndNoEnd()
    {
        var graph = Fixtures.Failed().Graph();

        Assert.Equal(
            [("start", GraphNodeState.Succeeded, 0), ("node:Fetch", GraphNodeState.Succeeded, 0), ("node:Match", GraphNodeState.Failed, 1)],
            graph.Nodes.Select(n => (n.Key.Id, n.State, n.Failures)));
        Assert.Equal([("start", "node:Fetch"), ("node:Fetch", "node:Match")], graph.Edges.Select(e => (e.From.Id, e.To.Id)));
        Assert.Null(graph.Current);
        Assert.Equal(["Post", "Report"], graph.NotVisited);
    }

    [Fact]
    public void ADeadLetteredBranch_FailsItsNode_EvenThoughTheJoinRanOn()
    {
        var graph = Fixtures.Survey().Graph();

        Assert.Equal(GraphNodeState.Failed, graph.Nodes.Single(n => n.Key.Id == "node:Explode").State);
        Assert.Equal("join · 1", graph.Edges.Single(e => e.From.Id == "node:Explode").Label);
        Assert.Equal(
            [("node:Plan", "node:Search", "fan-out ×2"), ("node:Plan", "node:Explode", "fan-out ×1")],
            graph.Edges.Where(e => e.Kind == GraphEdgeKind.FanOut).Select(e => (e.From.Id, e.To.Id, e.Label)));
    }

    [Fact]
    public void ARunThatWaitsOnAChild_NamesEachChildAgentOnItsEdge_AndMarksTheOneItWaitsOnRunning()
    {
        var graph = Fixtures.Child().Graph();

        Assert.Equal(
            [
                ("node:Start", "node:RunKyc", "child kyc-check"),
                ("node:RunKyc", "node:Provision", "child provision-workspace · running"),
            ],
            graph.Edges.Where(e => e.Kind == GraphEdgeKind.Child).Select(e => (e.From.Id, e.To.Id, e.Label)));
        var provision = graph.Nodes.Single(n => n.Key.Id == "node:Provision");
        Assert.Equal((GraphNodeState.Waiting, true), (provision.State, provision.Current));
        Assert.Equal(1, graph.Nodes.Single(n => n.Key.Id == "node:RunKyc").Visits);
    }

    [Fact]
    public void ADelayLoop_IsOneSelfLoop_ThatCountsItsDelays()
    {
        var graph = Fixtures.DelayLoop().Graph();

        var loop = graph.Edges.Single(e => e.Kind == GraphEdgeKind.Delay);
        Assert.Equal(("node:Check", "node:Check", 7, "delay · 7×"), (loop.From.Id, loop.To.Id, loop.Count, loop.Label));
        var check = graph.Nodes.Single(n => n.Key.Id == "node:Check");
        Assert.Equal((GraphNodeState.Waiting, true, 8), (check.State, check.Current, check.Visits));
    }

    [Fact]
    public void EdgesOfDifferentKinds_BetweenTheSameNodes_KeepTheirOwnCounts()
    {
        var graph = Fixtures.MixedKinds().Graph();

        Assert.Equal(
            [("node:Check", "node:Check", GraphEdgeKind.Next, 1, ""), ("node:Check", "node:Check", GraphEdgeKind.Delay, 2, "delay · 2×"),
                ("node:Check", "node:Report", GraphEdgeKind.Next, 1, ""), ("node:Check", "node:Report", GraphEdgeKind.Delay, 1, "delay · 1×")],
            graph.Edges.Where(e => e.From.Id == "node:Check").Select(e => (e.From.Id, e.To.Id, e.Kind, e.Count, e.Label)));
    }

    [Fact]
    public void EveryToneTheGraphAndTheBranchLanesShow_HasAStyle()
    {
        var css = AgentRunsCss();
        var chain = new SlotChain();
        AgentSlotView[] lanes =
        [
            chain.Node("A", new Decide.Complete()), chain.Node("B", new Decide.End(AgentRunStatus.Drained, [])), chain.Node("C", null, AgentSlotStatus.Failed),
            chain.Node("D", null, AgentSlotStatus.Cancelled), chain.Node("E", null, AgentSlotStatus.Running), chain.Node("F", null, AgentSlotStatus.Retrying),
        ];

        var missing = Enum.GetValues<GraphNodeState>().Select(AgentRunMarkup.Tone).Distinct()
            .Select(tone => $".ag-g-node--{tone} ")
            .Concat(lanes.Select(slot => $".ag-lane__fill--{AgentRunMarkup.Look(slot).Tone} "))
            .Concat(Enum.GetValues<GraphNodeState>().Select(state => $".ag-g-gate--{AgentRunMarkup.GateClass(state)}"))
            .Concat([".ag-g-gate--running.ag-is-current::before"])
            .Where(selector => !css.Contains(selector, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, $"no style for {string.Join(", ", missing)}");
    }

    [Fact]
    public void ARunningRun_IsAtTheSlotThatRuns()
    {
        var chain = new SlotChain();
        chain.Node("Listen", new Decide.Continue("Respond"));
        chain.Node("Respond", null, AgentSlotStatus.Running);
        var run = Fixtures.Run(chain, AgentRunStatus.Running);

        var graph = AgentGraph.Observe("Listen", ["Listen", "Respond"], chain.Slots, run);

        var respond = graph.Nodes.Single(n => n.Key.Id == "node:Respond");
        Assert.Equal((GraphNodeState.Running, true, (HoldBadge?)null), (respond.State, respond.Current, respond.Hold));
    }

    [Fact]
    public void AGateABudgetHolds_SaysTheBudgetIsExhausted()
    {
        var chain = new SlotChain();
        chain.Node("Draft", new Decide.Propose("publish-article", "Publish"));
        chain.Governed("publish-article", new Decide.Hold(AgentWaitReason.BudgetExhausted, null));
        chain.Governed("publish-article", null, AgentSlotStatus.Queued);
        var run = Fixtures.Run(chain, AgentRunStatus.Waiting, new AgentWait(AgentWaitReason.BudgetExhausted, null));

        var graph = AgentGraph.Observe("Draft", ["Draft", "Publish"], chain.Slots, run);

        var gate = graph.Nodes.Single(n => n.Key is GraphKey.Gate);
        Assert.Equal((GraphNodeState.Waiting, true, "budget exhausted"), (gate.State, gate.Current, gate.Caption));
        Assert.DoesNotContain(graph.Edges, e => e.From is GraphKey.Gate);
    }

    [Theory]
    [InlineData("asked again", "Waiting", "needs approval", "waiting")]
    [InlineData("approved, running", "Running", "deciding", "running")]
    [InlineData("approved, retrying", "Running", "deciding", "running")]
    [InlineData("approved, then held by a budget", "Waiting", "budget exhausted", "waiting")]
    [InlineData("approved, then held by a disable at dispatch", "Held", "paused", "waiting")]
    [InlineData("approved, then quarantined at node start", "Held", "quarantined", "waiting")]
    [InlineData("cancelled while it waited", "Cancelled", "cancelled", "cancelled")]
    [InlineData("approved, then refused its next node", "Failed", "refused", "failed")]
    public void AGateAfterAnApproval_SaysWhatItWaitsForNow(string story, string state, string caption, string look)
    {
        var chain = new SlotChain();
        var draft = chain.Node("Draft", new Decide.Propose("publish-article", "Publish"));
        var ask = new Decide.AwaitApproval("publish-article", draft.ExecutionId, "sha256:9c1e", [], Fixtures.T0.AddDays(2));
        chain.Governed("publish-article", ask);
        var (status, wait) = story switch
        {
            "asked again" => (AgentRunStatus.Waiting, AgentWaitReason.Approval),
            "approved, then held by a budget" => (AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted),
            "approved, then held by a disable at dispatch" => (AgentRunStatus.Waiting, AgentWaitReason.Paused),
            "approved, then quarantined at node start" => (AgentRunStatus.Waiting, AgentWaitReason.Quarantined),
            "cancelled while it waited" => (AgentRunStatus.Cancelled, (AgentWaitReason?)null),
            "approved, then refused its next node" => (AgentRunStatus.Failed, null),
            _ => (AgentRunStatus.Running, null),
        };
        switch (story)
        {
            case "asked again":
                chain.Governed("publish-article", ask);
                chain.Governed("publish-article", null, AgentSlotStatus.Queued);
                break;
            case "approved, running":
                chain.Governed("publish-article", null, AgentSlotStatus.Running);
                break;
            case "approved, retrying":
                chain.Governed("publish-article", null, AgentSlotStatus.Retrying);
                break;
            case "approved, then held by a budget":
                chain.Governed("publish-article", new Decide.Hold(AgentWaitReason.BudgetExhausted, null));
                chain.Governed("publish-article", null, AgentSlotStatus.Queued);
                break;
            case "approved, then held by a disable at dispatch":
                chain.Governed("publish-article", new Decide.Hold(AgentWaitReason.Paused, null));
                chain.Governed("publish-article", null, AgentSlotStatus.Queued);
                break;
            case "approved, then quarantined at node start":
                chain.Governed("publish-article", new Decide.Hold(AgentWaitReason.Quarantined, null));
                chain.Governed("publish-article", null, AgentSlotStatus.Queued);
                break;
            case "approved, then refused its next node":
                chain.Governed("publish-article", new Decide.Refuse("Publish", "Its next position 'Publish' is not in agent 'press' (version 2)."));
                break;
            default:
                chain.Governed("publish-article", null, AgentSlotStatus.Cancelled, attempts: 0);
                break;
        }
        var run = Fixtures.Run(chain, status, wait is { } reason ? new AgentWait(reason, null) { ExecutionId = chain.Slots[^1].ExecutionId } : null);

        var gate = AgentGraph.Observe("Draft", ["Draft", "Publish"], chain.Slots, run).Nodes.Single(n => n.Key is GraphKey.Gate);

        Assert.Equal((state, caption, look), (gate.State.ToString(), gate.Caption, AgentRunMarkup.GateClass(gate.State)));
    }

    [Theory]
    [InlineData(AgentEffectOutcome.Succeeded, "allowed")]
    [InlineData(AgentEffectOutcome.Denied, "denied")]
    [InlineData(AgentEffectOutcome.Unknown, "outcome unknown")]
    public void AGateNoApproverAnswered_SaysWhatItsPolicyDecided(AgentEffectOutcome outcome, string caption)
    {
        var chain = new SlotChain();
        var propose = chain.Node("Respond", new Decide.Propose("issue-credit", "Listen"));
        chain.Governed("issue-credit", new Decide.Govern("issue-credit", propose.ExecutionId, outcome, null, "Listen"));
        var run = Fixtures.Run(chain, AgentRunStatus.Completed);

        var graph = AgentGraph.Observe("Respond", ["Listen", "Respond"], chain.Slots, run);

        Assert.Equal(caption, graph.Nodes.Single(n => n.Key is GraphKey.Gate).Caption);
    }

    [Fact]
    public void ARunWhoseFirstSegmentWasPurged_SaysSo()
    {
        var scenario = Fixtures.DelayLoop();
        var run = scenario.Run with { Segments = [Guid.NewGuid()] };

        Assert.True(AgentGraph.Observe("Check", ["Check"], scenario.Slots, run).HistoryPurged);
        Assert.False(scenario.Graph().HistoryPurged);
    }

    private static string AgentRunsCss()
    {
        var assembly = typeof(BackWave.Dashboard.BackWaveDashboardOptions).Assembly;
        using var stream = assembly.GetManifestResourceStream(
            assembly.GetManifestResourceNames().Single(n => n.EndsWith("agent-runs.css", StringComparison.Ordinal)))!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void AFilterOnTheNodeAnEndColours_ShowsThatEnd_WhichTheStepListOtherwiseHides()
    {
        var line = new SlotChain();
        line.Node("Plan", new AgentSlotDecision.Continue("Search"));
        line.Node("Search", new AgentSlotDecision.End(AgentRunStatus.Drained, ["Drain run"]), attempts: 0, seconds: 0.02);
        var end = line.Slots[^1];

        Assert.DoesNotContain(end.ExecutionId, AgentSteps.SlotsOf(AgentSteps.Build(line.Slots, showSystem: false, limit: null)));
        Assert.DoesNotContain(end.ExecutionId, AgentSteps.SlotsOf(AgentSteps.Build(line.Slots, showSystem: false, limit: null, new GraphKey.Node("Plan"))));
        Assert.Contains(end.ExecutionId, AgentSteps.SlotsOf(AgentSteps.Build(line.Slots, showSystem: false, limit: null, new GraphKey.Node("Search"))));
    }

    [Fact]
    public void EveryCaptionANodeCanShow_FitsItsCaptionBoxInAtMostTwoLines_AndKeepsEveryWord()
    {
        int[] visits = [0, 1, 2, 99, 1_000, 99_999];
        var captions = Enum.GetValues<AgentRunStatus>().SelectMany(ending => visits.Select(v => AgentGraph.EndedCaption(v, ending)))
            .Append("refused")
            .Concat(Enum.GetValues<GraphNodeState>().SelectMany(state => visits.SelectMany(v => new[] { false, true }.Select(purged =>
                AgentGraph.NodeMeta(new GraphNode(new GraphKey.Node("Check"), state, v, 0, false, null, null), purged)))))
            .Distinct()
            .ToList();

        Assert.Contains("99 visits, then cancelled", captions);
        Assert.Contains("cancelled before it ran", captions);
        Assert.Contains("in purged segment", captions);
        Assert.All(captions, caption =>
        {
            var lines = AgentGraph.CaptionLines(caption);
            Assert.InRange(lines.Count, 1, 2);
            Assert.All(lines, line => Assert.True(line.Length <= AgentGraph.NodeCaptionChars, $"\"{line}\" of \"{caption}\" is over {AgentGraph.NodeCaptionChars} characters"));
            Assert.Equal(caption, string.Join(" ", lines));
        });
        Assert.Equal(["1 visit,", "then drained"], AgentGraph.CaptionLines("1 visit, then drained"));
        Assert.Equal(["2 visits,", "then completed"], AgentGraph.CaptionLines("2 visits, then completed"));
        Assert.Equal(["drained", "before it ran"], AgentGraph.CaptionLines("drained before it ran"));
        Assert.Equal(["in purged", "segment"], AgentGraph.CaptionLines("in purged segment"));
    }

    [Fact]
    public void NodeCaptionChars_FitTheCaptionBoxTheStylesheetLeavesBesideANodesIcon()
    {
        // Chrome draws 21 characters of the dashboard's 10.5 px mono font in 133 px: 0.603 em each.
        const double monoAdvance = 0.61;
        var css = Stylesheet("agent-runs.css");
        var node = Rule(css, ".ag-g-node");
        var nodeWidth = AgentGraph.Layout(Fixtures.Research().Graph()).Nodes.Single(n => n.Node.Key.Id == "node:Plan").Width;
        var box = nodeWidth
            - Px(node, @"border-left-width:\s*([\d.]+)px")
            - Px(Stylesheet("design-system.css"), @"--stroke-pen:\s*([\d.]+)px")
            - 2 * Px(node, @"padding:\s*0 ([\d.]+)px")
            - Px(Rule(css, ".ag-g-node__icon"), @"(?<![-\w])width:\s*([\d.]+)px")
            - Px(node, @"(?<![-\w])gap:\s*([\d.]+)px");
        var character = monoAdvance * Px(Rule(css, ".ag-g-node__text small"), @"font:\s*\d+ ([\d.]+)px");

        Assert.True(AgentGraph.NodeCaptionChars * character <= box, $"{AgentGraph.NodeCaptionChars} characters take {AgentGraph.NodeCaptionChars * character:F1} px; the caption box is {box:F1} px");
    }

    private static string Stylesheet(string name)
    {
        var assembly = typeof(BackWave.Dashboard.BackWaveDashboardOptions).Assembly;
        using var css = new StreamReader(assembly.GetManifestResourceStream(
            assembly.GetManifestResourceNames().Single(n => n.EndsWith(name, StringComparison.Ordinal)))!);
        return css.ReadToEnd();
    }

    private static string Rule(string css, string selector)
        => Assert.Single(Regex.Matches(css, $@"(?m)^{Regex.Escape(selector)} \{{([^}}]*)\}}")).Groups[1].Value;

    private static double Px(string css, string pattern)
        => double.Parse(Assert.Single(Regex.Matches(css, pattern)).Groups[1].Value, CultureInfo.InvariantCulture);
}
