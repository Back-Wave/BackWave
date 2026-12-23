using BackWave.Pro.Agents;
using BackWave.Testing;
using UseAndInclude = BackWave.Tests.Agents.UseAndInclude;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphTopologyTests
{
    private static readonly StateAddress SomeState = StateAddress.Of(new byte[32], [1]);

    private static string Chart(params string[] lines) => string.Concat(lines.Select(line => line + "\n"));

    private static AgentTopologyEdge Edge(string from, string to, string? label = null) => new() { From = from, To = to, Label = label };

    [Fact]
    public void ThePressReleaseGraph_ChartsLikeTheFollowup_WithoutItsLoop()
    {
        Assert.Equal(
            Chart(
                "%% agent press-release, version 1",
                "%% positions: write-draft, editor-review, escalate, publish, archive",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"write-draft\" as write_draft",
                "    state \"editor-review (wait for EditorReview)\" as editor_review",
                "    state \"escalate\" as escalate",
                "    state \"publish\" as publish",
                "    state \"archive\" as archive",
                "    state branch_1 <<choice>>",
                "    [*] --> write_draft",
                "    write_draft --> editor_review",
                "    editor_review --> branch_1 : EditorReview",
                "    branch_1 --> publish : s => s.Approved",
                "    branch_1 --> archive : otherwise",
                "    editor_review --> escalate : after 2 days",
                "    escalate --> branch_1",
                "    publish --> [*]",
                "    archive --> [*]"),
            PressReleaseGraph.Definition.Topology.ToMermaid());
    }

    [Fact]
    public void Then_ChartsAPositionPerStep_AndAnEdgeBetweenThem()
    {
        var topology = AgentGraph<SupportState>.Create("steps").Then<AnalyzeTicketNode>().Then<FinalizeNode>().Build().Topology;

        Assert.Equal(
            Chart(
                "%% agent steps, version 1",
                "%% positions: analyze-ticket, finalize",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"analyze-ticket\" as analyze_ticket",
                "    state \"finalize\" as finalize",
                "    [*] --> analyze_ticket",
                "    analyze_ticket --> finalize",
                "    finalize --> [*]"),
            topology.ToMermaid());
        Assert.Equal(
            [new() { Id = "analyze-ticket", Kind = AgentPositionKind.Step, TypeName = "AnalyzeTicketNode" },
                new AgentTopologyPosition { Id = "finalize", Kind = AgentPositionKind.Step, TypeName = "FinalizeNode" }],
            topology.Positions);
        Assert.Equal(("steps", 1, "analyze-ticket", AgentEdgeCoverage.Complete), (topology.Agent, topology.Version, topology.Start, topology.EdgeCoverage));
    }

    [Fact]
    public void Branch_ChartsAChoice_WithEachConditionsText_AndAFailArmAsAnEndThatSaysFail()
    {
        var topology = SupportIntakeGraph.Definition.Topology;

        Assert.Equal(
            Chart(
                "%% agent support-intake, version 3",
                "%% positions: analyze-ticket, page-on-call, draft-response, finalize",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"analyze-ticket\" as analyze_ticket",
                "    state \"page-on-call\" as page_on_call",
                "    state \"draft-response\" as draft_response",
                "    state \"finalize\" as finalize",
                "    state branch_1 <<choice>>",
                "    [*] --> analyze_ticket",
                "    analyze_ticket --> branch_1",
                "    branch_1 --> page_on_call : s => s.Severity == Severity.Outage",
                "    branch_1 --> [*] : s => s.Severity == Severity.Spam, fail",
                "    branch_1 --> draft_response : otherwise",
                "    page_on_call --> finalize",
                "    draft_response --> finalize",
                "    finalize --> [*]"),
            topology.ToMermaid());
        Assert.Equal([new AgentTopologyPoint { Id = "branch#1", Kind = AgentPointKind.Choice }], topology.Points);
        Assert.Contains(Edge("branch#1", AgentTopology.Failed, "s => s.Severity == Severity.Spam"), topology.Edges);
    }

    [Fact]
    public void Parallel_ChartsAFork_ToEachBranch_AndEachBranchToTheJoin()
    {
        Assert.Equal(
            Chart(
                "%% agent research-parallel, version 1",
                "%% positions: plan, search-web, search-documents, search-database, merge-findings, evaluate, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan\" as plan",
                "    state \"search-web\" as search_web",
                "    state \"search-documents\" as search_documents",
                "    state \"search-database\" as search_database",
                "    state \"merge-findings (join)\" as merge_findings",
                "    state \"evaluate\" as evaluate",
                "    state \"generate-report\" as generate_report",
                "    state parallel_1 <<fork>>",
                "    [*] --> plan",
                "    plan --> parallel_1",
                "    parallel_1 --> search_web",
                "    parallel_1 --> search_documents",
                "    parallel_1 --> search_database",
                "    search_web --> merge_findings",
                "    search_documents --> merge_findings",
                "    search_database --> merge_findings",
                "    merge_findings --> evaluate",
                "    evaluate --> generate_report",
                "    generate_report --> [*]"),
            ResearchParallelGraph.Definition.Topology.ToMermaid());
        Assert.Equal(AgentPositionKind.Join, ResearchParallelGraph.Definition.Topology.Positions.Single(p => p.Id == "merge-findings").Kind);
    }

    [Fact]
    public void Delay_ChartsALabeledEdge_AndNoPosition()
    {
        var topology = FollowUpGraph.Definition.Topology;

        Assert.Equal(["take-ticket", "close-ticket"], topology.Positions.Select(p => p.Id));
        Assert.Equal([Edge("take-ticket", "close-ticket", "delay 1 day"), Edge("close-ticket", AgentTopology.Completed)], topology.Edges);
        Assert.Contains("    take_ticket --> close_ticket : delay 1 day\n", topology.ToMermaid());
    }

    [Fact]
    public void WaitFor_ChartsTheSignalEdge_AndTheTimeoutEdge()
    {
        var topology = PressReleaseGraph.Definition.Topology;

        Assert.Equal(
            new AgentTopologyPosition { Id = "editor-review", Kind = AgentPositionKind.Wait, TypeName = "EditorReview" },
            topology.Positions.Single(p => p.Id == "editor-review"));
        Assert.Equal(
            [Edge("editor-review", "branch#1", "EditorReview"), Edge("editor-review", "escalate", "after 2 days")],
            topology.Edges.Where(e => e.From == "editor-review"));
    }

    [Fact]
    public void Propose_ChartsAPositionThatNamesTheEffect_AndItsOutcomeEdge()
    {
        var chart = RefundProposalGraph.Definition.Topology.ToMermaid();

        Assert.Contains("    state \"issue-refund (propose IssueRefund)\" as issue_refund\n", chart);
        Assert.Contains("    take_ticket --> issue_refund\n    issue_refund --> close_ticket : outcome\n", chart);
    }

    [Fact]
    public void Child_ChartsAPositionThatNamesTheChildAgent_AndItsOutcomeEdge()
    {
        var topology = RefundDeskGraph.Definition.Topology;

        Assert.Equal(
            new AgentTopologyPosition { Id = "refund-agent", Kind = AgentPositionKind.Child, TypeName = "RefundAgent" },
            topology.Positions.Single(p => p.Id == "refund-agent"));
        Assert.Contains("    state \"refund-agent (child RefundAgent)\" as refund_agent\n", topology.ToMermaid());
        Assert.Contains("    refund_agent --> close_ticket : outcome\n", topology.ToMermaid());
    }

    [Fact]
    public void Use_ChartsAGroupPerUse_AndAnEdgeThatCrossesAGroupsSideGoesThroughTheGroup()
    {
        var topology = UseAndInclude.DeepResearchGraph.Definition.Topology;

        Assert.Equal(
            Chart(
                "%% agent deep-research, version 1",
                "%% positions: plan, deep-search/search, deep-search/search-again, deep-search/evaluate, critique, second-pass/search, second-pass/search-again, second-pass/evaluate, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan\" as plan",
                "    state \"deep-search (fragment)\" as deep_search {",
                "        state \"search\" as deep_search_search",
                "        state \"search-again\" as deep_search_search_again",
                "        state \"evaluate\" as deep_search_evaluate",
                "        state deep_search_branch_1 <<choice>>",
                "        [*] --> deep_search_search",
                "        deep_search_search --> deep_search_branch_1",
                "        deep_search_branch_1 --> deep_search_search_again : s => s.Round #60; 2",
                "        deep_search_branch_1 --> deep_search_evaluate : otherwise",
                "        deep_search_search_again --> deep_search_evaluate",
                "        deep_search_evaluate --> [*]",
                "    }",
                "    state \"critique\" as critique",
                "    state \"second-pass (fragment deep-search)\" as second_pass {",
                "        state \"search\" as second_pass_search",
                "        state \"search-again\" as second_pass_search_again",
                "        state \"evaluate\" as second_pass_evaluate",
                "        state second_pass_branch_1 <<choice>>",
                "        [*] --> second_pass_search",
                "        second_pass_search --> second_pass_branch_1",
                "        second_pass_branch_1 --> second_pass_search_again : s => s.Round #60; 2",
                "        second_pass_branch_1 --> second_pass_evaluate : otherwise",
                "        second_pass_search_again --> second_pass_evaluate",
                "        second_pass_evaluate --> [*]",
                "    }",
                "    state \"generate-report\" as generate_report",
                "    [*] --> plan",
                "    plan --> deep_search",
                "    deep_search --> critique",
                "    critique --> second_pass",
                "    second_pass --> generate_report",
                "    generate_report --> [*]"),
            topology.ToMermaid());
        Assert.Equal(
            [new() { Id = "deep-search", Kind = AgentGroupKind.Fragment, Name = "deep-search" },
                new AgentTopologyGroup { Id = "second-pass", Kind = AgentGroupKind.Fragment, Name = "deep-search" }],
            topology.Groups);
        Assert.Equal("second-pass", topology.Positions.Single(p => p.Id == "second-pass/search-again").Group);
        Assert.Equal(
            [new() { Id = "deep-search/branch#1", Kind = AgentPointKind.Choice, Group = "deep-search" },
                new AgentTopologyPoint { Id = "second-pass/branch#1", Kind = AgentPointKind.Choice, Group = "second-pass" }],
            topology.Points);
    }

    [Fact]
    public void Use_InsideAUse_NestsTheGroups_AndEachGroupNamesTheOneAroundIt()
    {
        var topology = AgentGraph<ResearchState>.Create("nested").Use(UseAndInclude.ResearchFragments.Outer).Build().Topology;

        Assert.Equal(
            [new() { Id = "outer", Kind = AgentGroupKind.Fragment, Name = "outer" },
                new AgentTopologyGroup { Id = "outer/deep-search", Kind = AgentGroupKind.Fragment, Name = "deep-search", Parent = "outer" }],
            topology.Groups);
        Assert.Equal(
            Chart(
                "%% agent nested, version 1",
                "%% positions: outer/plan, outer/deep-search/search, outer/deep-search/search-again, outer/deep-search/evaluate",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"outer (fragment)\" as outer {",
                "        state \"plan\" as outer_plan",
                "        state \"deep-search (fragment)\" as outer_deep_search {",
                "            state \"search\" as outer_deep_search_search",
                "            state \"search-again\" as outer_deep_search_search_again",
                "            state \"evaluate\" as outer_deep_search_evaluate",
                "            state outer_deep_search_branch_1 <<choice>>",
                "            [*] --> outer_deep_search_search",
                "            outer_deep_search_search --> outer_deep_search_branch_1",
                "            outer_deep_search_branch_1 --> outer_deep_search_search_again : s => s.Round #60; 2",
                "            outer_deep_search_branch_1 --> outer_deep_search_evaluate : otherwise",
                "            outer_deep_search_search_again --> outer_deep_search_evaluate",
                "            outer_deep_search_evaluate --> [*]",
                "        }",
                "        [*] --> outer_plan",
                "        outer_plan --> outer_deep_search",
                "        outer_deep_search --> [*]",
                "    }",
                "    [*] --> outer",
                "    outer --> [*]"),
            topology.ToMermaid());
    }

    [Fact]
    public void Include_ChartsAGroupOfTheClassesNodes_WithNoEdgeBetweenThem_SoTheEdgesArePartial()
    {
        var topology = UseAndInclude.TriagedIntakeGraph.Definition.Topology;

        Assert.Equal(AgentEdgeCoverage.Partial, topology.EdgeCoverage);
        Assert.Equal([new AgentTopologyGroup { Id = "triage", Kind = AgentGroupKind.Include, Name = "TriageRouter" }], topology.Groups);
        Assert.Equal(
            Chart(
                "%% agent triaged-intake, version 1",
                "%% positions: analyze-ticket, triage/Classify, triage/PageOnCall, finalize",
                "stateDiagram-v2",
                "    direction LR",
                "    %% An included agent class routes in code, so the chart shows no edges between its nodes.",
                "    state \"analyze-ticket\" as analyze_ticket",
                "    state \"triage (include TriageRouter)\" as triage {",
                "        state \"Classify\" as triage_Classify",
                "        state \"PageOnCall\" as triage_PageOnCall",
                "        [*] --> triage_Classify",
                "        triage_Classify --> [*]",
                "        triage_PageOnCall --> [*]",
                "    }",
                "    state \"finalize\" as finalize",
                "    [*] --> analyze_ticket",
                "    analyze_ticket --> triage",
                "    triage --> finalize",
                "    finalize --> [*]"),
            topology.ToMermaid());
    }

    [Fact]
    public void AnAgentClass_HasItsPositionsAndStart_AndNoEdges()
    {
        var topology = SupportIntakeClass.Definition.Topology;

        Assert.Equal(("support-intake-class", 3, "Analyze", AgentEdgeCoverage.None), (topology.Agent, topology.Version, topology.Start, topology.EdgeCoverage));
        Assert.Equal(["Analyze", "Draft", "Finalize", "Page"], topology.Positions.Select(p => p.Id));
        Assert.All(topology.Positions, p => Assert.Equal((AgentPositionKind.Node, null, null), (p.Kind, p.TypeName, p.Group)));
        Assert.Empty(topology.Edges);
        Assert.Empty(topology.Points);
        Assert.Empty(topology.Groups);
        Assert.Equal(
            Chart(
                "%% agent support-intake-class, version 3",
                "%% positions: Analyze, Draft, Finalize, Page",
                "stateDiagram-v2",
                "    direction LR",
                "    %% The agent routes in code, so the chart shows no edges.",
                "    state \"Analyze\" as Analyze",
                "    state \"Draft\" as Draft",
                "    state \"Finalize\" as Finalize",
                "    state \"Page\" as Page",
                "    [*] --> Analyze"),
            topology.ToMermaid());
    }

    [Fact]
    public void ChoicesAndForks_AreNumberedInTheOrderTheChainIsWritten()
    {
        var model = AgentGraph<SupportState>
            .Create("numbered")
            .Then<AnalyzeTicketNode>()
            .Branch(branch => branch
                .When(s => s.Severity == Severity.Outage)
                    .Then<PageOnCallNode>()
                    .Branch(inner => inner
                        .When(s => s.Trail.Count > 3)
                            .Then<DraftResponseNode>()))
            .Then<FinalizeNode>(name: "middle")
            .Branch(branch => branch
                .When(s => s.Severity == Severity.Spam)
                    .Complete())
            .Then<FinalizeNode>()
            .Compile();

        Assert.Empty(model.Problems);
        Assert.Equal(
            [("analyze-ticket", "branch#1"), ("page-on-call", "branch#2"), ("middle", "branch#3")],
            model.Edges.Where(e => e.To.StartsWith("branch#", StringComparison.Ordinal)).Select(e => (e.From, e.To)).Distinct());
    }

    [Fact]
    public void AnEdgeThatTwoRoutesEnter_IsListedOnce()
    {
        var model = AgentGraph<DraftState>
            .Create("press-release")
            .Then<WriteDraftNode>()
            .WaitFor<EditorReview>(TimeSpan.FromDays(2), (s, review) => s.Apply(review), late => late.Then<EscalateNode>())
            .Branch(branch => branch
                .When(s => s.Approved)
                    .Then<PublishNode>()
                .Otherwise()
                    .Then<ArchiveNode>())
            .Compile();

        var edges = model.Edges.ToList();
        Assert.Equal(edges.Distinct().Count(), edges.Count);
        Assert.Single(edges, e => e.To == "publish");
    }

    [Fact]
    public void AWhenLabel_IsTheConditionsTextOnOneLine_AndAnExplicitLabelStaysAsWritten()
    {
        var model = AgentGraph<SupportState>
            .Create("labels")
            .Then<AnalyzeTicketNode>()
            .Branch(branch => branch
                .When(s =>
                    s.Severity == Severity.Outage
                        &&   s.Trail.Count > 0)
                    .Then<PageOnCallNode>()
                .When(s => s.Severity == Severity.Spam, label: "spam,  then  stop")
                    .Complete())
            .Compile();

        Assert.Equal(
            ["s => s.Severity == Severity.Outage && s.Trail.Count > 0", "spam,  then  stop", "otherwise"],
            model.Edges.Where(e => e.From == "branch#1").Select(e => e.Label));
    }

    [Fact]
    public void ALabel_IsEscapedInTheChart_SoMermaidReadsItAsText()
    {
        var chart = AgentGraph<SupportState>
            .Create("escapes")
            .Then<AnalyzeTicketNode>()
            .Branch(branch => branch
                .When(s => s.Ticket == "a", label: "a: \"b\"; #c {d} <e> [f] 100% \\g")
                    .Complete()
                .When(s => s.Ticket == "b", label: "isDirection  lr")
                    .Complete()
                .When(s => s.Ticket == "c", label: "direction\u00A0TB")
                    .Complete())
            .Build()
            .Topology
            .ToMermaid();

        Assert.Contains("    branch_1 --> [*] : a#58; #34;b#34;#59; #35;c #123;d#125; #60;e> #91;f#93; 100#37; #92;g\n", chart);
        Assert.Contains("    branch_1 --> [*] : isDirection#32;#32;lr\n", chart);
        Assert.Contains("    branch_1 --> [*] : direction#160;TB\n", chart);
    }

    [Fact]
    public void AFragmentOfOnlyABranch_ChartsAsAGroupAroundItsChoice_AndEachExitKeepsItsLabel()
    {
        var guard = AgentFragment<DraftState>.Create("guard", f => f.Branch(b => b.When(s => s.Approved, "approved").Complete()));
        var definition = AgentGraph<DraftState>.Create("guarded").Then<WriteDraftNode>().Use(guard).Then<PublishNode>().Build();

        Assert.Equal(
            Chart(
                "%% agent guarded, version 1",
                "%% positions: write-draft, publish",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"write-draft\" as write_draft",
                "    state \"publish\" as publish",
                "    state \"guard (fragment)\" as guard {",
                "        state guard_branch_1 <<choice>>",
                "        [*] --> guard_branch_1",
                "        guard_branch_1 --> [*] : approved",
                "        guard_branch_1 --> [*] : otherwise",
                "    }",
                "    [*] --> write_draft",
                "    write_draft --> guard",
                "    guard --> [*] : approved",
                "    guard --> publish : otherwise",
                "    publish --> [*]"),
            definition.Topology.ToMermaid());
    }

    [Fact]
    public void AFragmentOfOnlyADelay_HasNoGroup()
    {
        var pause = AgentFragment<DraftState>.Create("pause", f => f.Delay(TimeSpan.FromMinutes(5)));
        var definition = AgentGraph<DraftState>.Create("paused").Then<WriteDraftNode>().Use(pause).Then<PublishNode>().Build();

        Assert.Empty(definition.Topology.Groups);
        Assert.Equal(
            Chart(
                "%% agent paused, version 1",
                "%% positions: write-draft, publish",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"write-draft\" as write_draft",
                "    state \"publish\" as publish",
                "    [*] --> write_draft",
                "    write_draft --> publish : delay 5 minutes",
                "    publish --> [*]"),
            definition.Topology.ToMermaid());
    }

    [Fact]
    public void APositionAndAGroupWithOneId_GetTwoChartIds()
    {
        var inner = AgentFragment<DraftState>.Create("inner", f => f.Then<PublishNode>());
        var definition = AgentGraph<DraftState>.Create("clash").Then<WriteDraftNode>(name: "search").Use(inner, name: "search").Build();

        Assert.Equal(
            Chart(
                "%% agent clash, version 1",
                "%% positions: search, search/publish",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"search\" as search",
                "    state \"search (fragment inner)\" as search_2 {",
                "        state \"publish\" as search_publish",
                "        [*] --> search_publish",
                "        search_publish --> [*]",
                "    }",
                "    [*] --> search",
                "    search --> search_2",
                "    search_2 --> [*]"),
            definition.Topology.ToMermaid());
    }

    [Fact]
    public void AChartStateId_IsUnique_NeverAMermaidKeyword_AndStartsWithALetter()
    {
        static ValueTask<NodeResult<SupportState>> Done(IServiceProvider services, SupportState state, AgentContext context)
            => ValueTask.FromResult<NodeResult<SupportState>>(new NodeResult<SupportState>.Complete(state));
        var definition = new AgentDefinition<SupportState>(
            "odd-names", 1, "state", new Dictionary<string, AgentNode<SupportState>> { ["state"] = Done, ["a-b"] = Done, ["a_b"] = Done, ["9 lives"] = Done, ["href"] = Done });

        Assert.Equal(
            Chart(
                "%% agent odd-names, version 1",
                "%% positions: 9 lives, a-b, a_b, href, state",
                "stateDiagram-v2",
                "    direction LR",
                "    %% The agent routes in code, so the chart shows no edges.",
                "    state \"9 lives\" as s_9_lives",
                "    state \"a-b\" as a_b",
                "    state \"a_b\" as a_b_2",
                "    state \"href\" as href_",
                "    state \"state\" as state_",
                "    [*] --> state_"),
            definition.Topology.ToMermaid());
    }

    [Fact]
    public void Moved_TakesARunParkedAtTheOldIdToTheNewPosition()
    {
        var renamed = PressRelease(version: 2, moved: true);

        Assert.Equal(new Dictionary<string, string> { ["editor-review"] = "review" }, renamed.Moved);
        Assert.Equal(
            new SlotWork.RunNode("review", SomeState),
            AgentRuns.Place(new SlotWork.RunNode("editor-review", SomeState), renamed, routedBy: 1, attempt: 1, maxAttempts: 10));
    }

    [Fact]
    public void ARunParkedAtARenamedPositionWithoutAMove_IsRefused_WithTheMoveAndTheDeployedPositions()
    {
        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.RunNode("editor-review", SomeState), PressRelease(version: 2, moved: false), routedBy: 1, attempt: 1, maxAttempts: 10));

        Assert.Equal(
            "Its next position 'editor-review' is not in graph 'press-release' (version 2). "
                + "The deployed graph has: write-draft, review, escalate, publish, archive. "
                + "Add .Moved(\"editor-review\", \"<new id>\") to the graph to continue runs parked at it.",
            refused.Reason);
    }

    [Fact]
    public void Build_RefusesAMoveFromAPositionTheGraphHas_ToOneItLacks_AndTwoMovesFromOneId()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("bad-moves")
            .Then<AnalyzeTicketNode>()
            .Then<FinalizeNode>()
            .Moved("analyze-ticket", "finalize")
            .Moved("triage", "triage-v2")
            .Moved("draft", "finalize")
            .Moved("draft", "analyze-ticket")
            .Build());

        Assert.Equal(
            [
                ".Moved(\"analyze-ticket\", \"finalize\") moves 'analyze-ticket', which is a position of the graph. A move maps only an id the graph no longer has. "
                    + "Remove the move, or give the position another id.",
                ".Moved(\"triage\", \"triage-v2\") moves to 'triage-v2', which is not a position of the graph. "
                    + "Move it to a position the graph has: analyze-ticket, finalize.",
                "2 moves map 'draft': .Moved(\"draft\", \"finalize\"), .Moved(\"draft\", \"analyze-ticket\"). "
                    + "A run at 'draft' goes on at one position. Keep one move.",
            ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesAMoveFromAnIdThatAnIncludedClassAlreadyMoves()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("double-move")
            .Then<AnalyzeTicketNode>()
            .Include<UseAndInclude.TriageRouter>("triage")
            .Moved("triage/Page", "triage/Classify")
            .Build());

        Assert.Equal(
            ["2 moves map 'triage/Page': .Moved(\"triage/Page\", \"triage/Classify\"), the [AgentNode(MovedFrom)] of an included class, to 'triage/PageOnCall'. "
                + "A run at 'triage/Page' goes on at one position. Keep one move."],
            refused.Problems);
    }

    [Fact]
    public void ARenamedPosition_FailsTheManifestTestWithTheDiff_AndPassesWithAMoveARaisedVersionAndAnUpdate()
    {
        var folder = Directory.CreateTempSubdirectory("fl-f11-manifest-");
        var path = Path.Combine(folder.FullName, "press-release.mmd");
        try
        {
            Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);
            File.WriteAllText(path, PressRelease(version: 1, moved: false, name: null).Topology.ToMermaid());

            var renamed = Assert.Throws<InvalidOperationException>(
                () => AgentGraphManifest.Verify(PressRelease(version: 1, moved: false).Topology.ToMermaid(), path));
            Assert.StartsWith(
                "The positions of agent 'press-release' changed, and its version is still 1 (added: review; removed: editor-review). ",
                renamed.Message);
            Assert.Contains("- %% positions: write-draft, editor-review, escalate, publish, archive\n+ %% positions: write-draft, review, escalate, publish, archive\n", renamed.Message);
            Assert.Contains("- %% agent press-release, version 1\n", Assert.Throws<InvalidOperationException>(
                () => AgentGraphManifest.Verify(PressRelease(version: 2, moved: true).Topology.ToMermaid(), path)).Message);

            Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, "1");
            AgentGraphManifest.Verify(PressRelease(version: 2, moved: true).Topology.ToMermaid(), path);
            Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);

            AgentGraphManifest.Verify(PressRelease(version: 2, moved: true).Topology.ToMermaid(), path);
            Assert.Equal(PressRelease(version: 2, moved: true).Topology.ToMermaid(), File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);
            folder.Delete(recursive: true);
        }
    }

    private static AgentDefinition PressRelease(int version, bool moved, string? name = "review")
    {
        var graph = AgentGraph<DraftState>
            .Create("press-release")
            .Version(version)
            .Then<WriteDraftNode>()
            .WaitFor<EditorReview>(TimeSpan.FromDays(2), (s, review) => s.Apply(review), late => late.Then<EscalateNode>(), name: name)
            .Branch(branch => branch
                .When(s => s.Approved)
                    .Then<PublishNode>()
                .Otherwise()
                    .Then<ArchiveNode>());
        return (moved ? graph.Moved("editor-review", "review") : graph).Build();
    }
}
