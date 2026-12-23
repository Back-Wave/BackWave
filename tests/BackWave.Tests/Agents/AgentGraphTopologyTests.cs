using BackWave.Pro.Agents;
using BackWave.Testing;
using Charting = BackWave.Tests.Agents.Charting;
using Repeating = BackWave.Tests.Agents.Repeating;
using UseAndInclude = BackWave.Tests.Agents.UseAndInclude;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphTopologyTests
{
    private static readonly StateAddress SomeState = StateAddress.Of(new byte[32], [1]);

    private static string Chart(params string[] lines) => string.Concat(lines.Select(line => line + "\n"));

    private static AgentTopologyEdge Edge(string from, string to, string? label = null) => new() { From = from, To = to, Label = label };

    [Fact]
    public void ThePressReleaseGraph_ChartsLikeTheFollowup_ItsLoopAGroupWithAChoiceAtItsEnd()
    {
        var topology = Charting.PressReleaseAgent.Definition.Topology;

        Assert.Equal(
            Chart(
                "%% agent press-release, version 1",
                "%% positions: write-draft, editor-review, escalate, publish, archive",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"write-draft-loop (loop)\" as write_draft_loop {",
                "        state \"write-draft\" as write_draft",
                "        state \"editor-review (wait for EditorReview)\" as editor_review",
                "        state \"escalate\" as escalate",
                "        state write_draft_loop_until <<choice>>",
                "        [*] --> write_draft",
                "        write_draft --> editor_review",
                "        editor_review --> write_draft_loop_until : EditorReview",
                "        write_draft_loop_until --> [*] : s => s.Approved || s.Escalated, or pass 3",
                "        write_draft_loop_until --> write_draft : again",
                "        editor_review --> escalate : after 2 days",
                "        escalate --> write_draft_loop_until",
                "    }",
                "    state \"publish\" as publish",
                "    state \"archive\" as archive",
                "    state branch_1 <<choice>>",
                "    [*] --> write_draft_loop",
                "    write_draft_loop --> branch_1 : s => s.Approved || s.Escalated, or pass 3",
                "    branch_1 --> publish : s => s.Approved",
                "    branch_1 --> archive : otherwise",
                "    publish --> [*]",
                "    archive --> [*]"),
            topology.ToMermaid());
        Assert.Equal([new AgentTopologyGroup { Id = "write-draft-loop", Kind = AgentGroupKind.Loop, Name = "write-draft-loop" }], topology.Groups);
        Assert.Equal(
            [new() { Id = "write-draft-loop#until", Kind = AgentPointKind.Choice, Group = "write-draft-loop" },
                new AgentTopologyPoint { Id = "branch#1", Kind = AgentPointKind.Choice }],
            topology.Points);
        Assert.Equal(
            ["write-draft-loop", "write-draft-loop", "write-draft-loop", null, null],
            topology.Positions.Select(p => p.Group));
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
    public void AGraphThatRequiresApproval_ChartsEveryDurableConstruct_AsTheSameGraphWithoutTheApprovalDoes()
    {
        static AgentGraph<SupportCase> Desk(bool approval)
        {
            var graph = AgentGraph<SupportCase>.Create("approval-desk").Requires("payments.refund");
            return approval ? graph.RequireApproval<IssueRefund>(refund => refund.Amount > 50m, reason: "a refund over 50.00 needs a person") : graph;
        }
        static AgentDefinition Chain(AgentGraph<SupportCase> graph) => graph
            .Then<ReadCustomerNode>()
            .Delay(TimeSpan.FromHours(1))
            .Then<ResolveCaseNode>(name: "triage")
            .WaitFor<EditorReview>(TimeSpan.FromDays(2), (s, review) => s.With("reviewed"), late => late.Then<ResolveCaseNode>(name: "escalate"))
            .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), onOutcome: (s, outcome) => s.Fold(outcome))
            .Child<RefundAgent, RefundState>(start: s => new RefundState(s.Order, s.Amount), onEnd: (s, child) => s.With("refunded"))
            .Then<ResolveCaseNode>()
            .Build();

        var approved = Chain(Desk(approval: true));

        Assert.Single(approved.Policies);
        Assert.Equal(Chain(Desk(approval: false)).Topology.ToMermaid(), approved.Topology.ToMermaid());
        Assert.Equal(
            Chart(
                "%% agent approval-desk, version 1",
                "%% positions: read-customer, triage, editor-review, issue-refund, escalate, refund-agent, resolve-case",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"read-customer\" as read_customer",
                "    state \"triage\" as triage",
                "    state \"editor-review (wait for EditorReview)\" as editor_review",
                "    state \"issue-refund (propose IssueRefund)\" as issue_refund",
                "    state \"escalate\" as escalate",
                "    state \"refund-agent (child RefundAgent)\" as refund_agent",
                "    state \"resolve-case\" as resolve_case",
                "    [*] --> read_customer",
                "    read_customer --> triage : delay 1 hour",
                "    triage --> editor_review",
                "    editor_review --> issue_refund : EditorReview",
                "    editor_review --> escalate : after 2 days",
                "    issue_refund --> refund_agent : outcome",
                "    escalate --> issue_refund",
                "    refund_agent --> resolve_case : outcome",
                "    resolve_case --> [*]"),
            approved.Topology.ToMermaid());
    }

    [Fact]
    public void AGraphThatStartsWithADelay_ChartsItsStartRoutingPosition_AsARoute()
    {
        var topology = AgentGraph<SupportCase>
            .Create("delayed-desk")
            .Delay(TimeSpan.FromHours(1))
            .Then<ReadCustomerNode>()
            .Build()
            .Topology;

        Assert.Equal("start", topology.Start);
        Assert.Equal(new AgentTopologyPosition { Id = "start", Kind = AgentPositionKind.Route, TypeName = null }, topology.Positions[0]);
        Assert.Equal(
            Chart(
                "%% agent delayed-desk, version 1",
                "%% positions: start, read-customer",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"start (route)\" as start",
                "    state \"read-customer\" as read_customer",
                "    [*] --> start",
                "    start --> read_customer : delay 1 hour",
                "    read_customer --> [*]"),
            topology.ToMermaid());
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
    public void AnAgentClass_ChartsTheEdgesItsNodesReturn_WithCompleteCoverage_AndMatchesItsCheckedInChart()
    {
        var topology = SupportIntakeClass.Definition.Topology;

        Assert.Equal(("support-intake-class", 3, "Analyze", AgentEdgeCoverage.Complete), (topology.Agent, topology.Version, topology.Start, topology.EdgeCoverage));
        Assert.Equal(["Analyze", "Draft", "Finalize", "Page"], topology.Positions.Select(p => p.Id));
        Assert.All(topology.Positions, p => Assert.Equal((AgentPositionKind.Node, null, null), (p.Kind, p.TypeName, p.Group)));
        Assert.Equal(
            [
                Edge("Analyze", "Page"), Edge("Analyze", AgentTopology.Failed), Edge("Analyze", "Draft"), Edge("Page", "Finalize"), Edge("Draft", "Finalize"),
                Edge("Finalize", AgentTopology.Completed),
            ],
            topology.Edges);
        Assert.Empty(topology.Points);
        Assert.Empty(topology.Groups);
        AgentGraphManifest.Verify(topology.ToMermaid(), "Agents/support-intake-class.mmd");
    }

    [Fact]
    public void Repeat_ChartsAGroupAroundItsBody_AndAChoiceAtItsEnd_ThatExitsWithTheUntilAndTheCap_OrGoesBack()
    {
        Assert.Equal(
            Chart(
                "%% agent research-loop, version 1",
                "%% positions: plan, search, evaluate, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan\" as plan",
                "    state \"search-loop (loop)\" as search_loop {",
                "        state \"search\" as search",
                "        state \"evaluate\" as evaluate",
                "        state search_loop_until <<choice>>",
                "        [*] --> search",
                "        search --> evaluate",
                "        evaluate --> search_loop_until",
                "        search_loop_until --> [*] : s => s.IsSufficient, or pass 3",
                "        search_loop_until --> search : again",
                "    }",
                "    state \"generate-report\" as generate_report",
                "    [*] --> plan",
                "    plan --> search_loop",
                "    search_loop --> generate_report : s => s.IsSufficient, or pass 3",
                "    generate_report --> [*]"),
            Repeating.ResearchLoopGraph.Definition.Topology.ToMermaid());
    }

    [Fact]
    public void Repeat_WithEvery_ChartsTheWaitOnTheEdgeBack()
    {
        Assert.Equal(
            Chart(
                "%% agent shipment-watch, version 1",
                "%% positions: check-shipment",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"check-shipment-loop (loop)\" as check_shipment_loop {",
                "        state \"check-shipment\" as check_shipment",
                "        state check_shipment_loop_until <<choice>>",
                "        [*] --> check_shipment",
                "        check_shipment --> check_shipment_loop_until",
                "        check_shipment_loop_until --> [*] : s => s.Status == #34;delivered#34;, or pass 24",
                "        check_shipment_loop_until --> check_shipment : again, delay 1 hour",
                "    }",
                "    state branch_1 <<choice>>",
                "    [*] --> check_shipment_loop",
                "    check_shipment_loop --> branch_1 : s => s.Status == #34;delivered#34;, or pass 24",
                "    branch_1 --> [*] : s => s.Status != #34;delivered#34;, fail",
                "    branch_1 --> [*] : otherwise"),
            Repeating.ShipmentWatchGraph.Definition.Topology.ToMermaid());
    }

    [Fact]
    public void Repeat_InsideARepeat_NestsTheGroups_AndListsLoopsAndChoicesInChainOrder()
    {
        var topology = Repeating.NestedLoopGraph.Definition.Topology;

        Assert.Equal(
            Chart(
                "%% agent nested-loop, version 1",
                "%% positions: plan, search, evaluate, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan-loop (loop)\" as plan_loop {",
                "        state \"plan\" as plan",
                "        state \"search-loop (loop)\" as search_loop {",
                "            state \"search\" as search",
                "            state search_loop_until <<choice>>",
                "            [*] --> search",
                "            search --> search_loop_until",
                "            search_loop_until --> [*] : pass 2",
                "            search_loop_until --> search : again",
                "        }",
                "        state \"evaluate\" as evaluate",
                "        state plan_loop_until <<choice>>",
                "        [*] --> plan",
                "        plan --> search_loop",
                "        search_loop --> evaluate : pass 2",
                "        evaluate --> plan_loop_until",
                "        plan_loop_until --> [*] : pass 2",
                "        plan_loop_until --> plan : again",
                "    }",
                "    state \"generate-report\" as generate_report",
                "    [*] --> plan_loop",
                "    plan_loop --> generate_report : pass 2",
                "    generate_report --> [*]"),
            topology.ToMermaid());
        Assert.Equal(
            [new() { Id = "plan-loop", Kind = AgentGroupKind.Loop, Name = "plan-loop" },
                new AgentTopologyGroup { Id = "search-loop", Kind = AgentGroupKind.Loop, Name = "search-loop", Parent = "plan-loop" }],
            topology.Groups);
        Assert.Equal(
            [new() { Id = "search-loop#until", Kind = AgentPointKind.Choice, Group = "search-loop" },
                new AgentTopologyPoint { Id = "plan-loop#until", Kind = AgentPointKind.Choice, Group = "plan-loop" }],
            topology.Points);
    }

    [Fact]
    public void Repeat_InsideAFragment_IsAGroupInsideTheFragmentsGroup_UnderItsPrefix()
    {
        var topology = Repeating.FragmentLoopGraph.Definition.Topology;

        Assert.Equal(
            Chart(
                "%% agent fragment-loop, version 1",
                "%% positions: plan, first/search, first/evaluate, second/search, second/evaluate, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan\" as plan",
                "    state \"first (fragment deep-search)\" as first {",
                "        state \"search-loop (loop)\" as first_search_loop {",
                "            state \"search\" as first_search",
                "            state \"evaluate\" as first_evaluate",
                "            state first_search_loop_until <<choice>>",
                "            [*] --> first_search",
                "            first_search --> first_evaluate",
                "            first_evaluate --> first_search_loop_until",
                "            first_search_loop_until --> [*] : s => s.IsSufficient, or pass 2",
                "            first_search_loop_until --> first_search : again",
                "        }",
                "        [*] --> first_search_loop",
                "        first_search_loop --> [*] : s => s.IsSufficient, or pass 2",
                "    }",
                "    state \"second (fragment deep-search)\" as second {",
                "        state \"search-loop (loop)\" as second_search_loop {",
                "            state \"search\" as second_search",
                "            state \"evaluate\" as second_evaluate",
                "            state second_search_loop_until <<choice>>",
                "            [*] --> second_search",
                "            second_search --> second_evaluate",
                "            second_evaluate --> second_search_loop_until",
                "            second_search_loop_until --> [*] : s => s.IsSufficient, or pass 2",
                "            second_search_loop_until --> second_search : again",
                "        }",
                "        [*] --> second_search_loop",
                "        second_search_loop --> [*] : s => s.IsSufficient, or pass 2",
                "    }",
                "    state \"generate-report\" as generate_report",
                "    [*] --> plan",
                "    plan --> first",
                "    first --> second : s => s.IsSufficient, or pass 2",
                "    second --> generate_report : s => s.IsSufficient, or pass 2",
                "    generate_report --> [*]"),
            topology.ToMermaid());
        Assert.Equal(
            [new() { Id = "first", Kind = AgentGroupKind.Fragment, Name = "deep-search" },
                new AgentTopologyGroup { Id = "first/search-loop", Kind = AgentGroupKind.Loop, Name = "search-loop", Parent = "first" },
                new AgentTopologyGroup { Id = "second", Kind = AgentGroupKind.Fragment, Name = "deep-search" },
                new AgentTopologyGroup { Id = "second/search-loop", Kind = AgentGroupKind.Loop, Name = "search-loop", Parent = "second" }],
            topology.Groups);
        Assert.Equal("first/search-loop", topology.Positions.Single(p => p.Id == "first/evaluate").Group);
    }

    [Fact]
    public void Repeat_HoldingAWaitAndAParallelBlock_ChartsBothInsideTheLoop()
    {
        var topology = AgentGraph<FindingsState>
            .Create("reviewed-loop")
            .Repeat(loop => loop
                .Then<PlanNode>()
                .WaitFor<EditorReview>(TimeSpan.FromHours(6), (s, review) => s.With("reviewed"), late => late.Then<EvaluateNode>())
                .Parallel(parallel => parallel
                    .Branch<SearchWebNode>()
                    .Branch<SearchDocumentsNode>()
                    .Join<MergeFindingsNode>())
                .Until(s => s.Findings.Count >= 4)
                .MaxIterations(3))
            .Then<GenerateReportNode>()
            .Build()
            .Topology;

        Assert.Equal(
            Chart(
                "%% agent reviewed-loop, version 1",
                "%% positions: plan, editor-review, evaluate, search-web, search-documents, merge-findings, generate-report",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"plan-loop (loop)\" as plan_loop {",
                "        state \"plan\" as plan",
                "        state \"editor-review (wait for EditorReview)\" as editor_review",
                "        state \"evaluate\" as evaluate",
                "        state \"search-web\" as search_web",
                "        state \"search-documents\" as search_documents",
                "        state \"merge-findings (join)\" as merge_findings",
                "        state parallel_1 <<fork>>",
                "        state plan_loop_until <<choice>>",
                "        [*] --> plan",
                "        plan --> editor_review",
                "        editor_review --> parallel_1 : EditorReview",
                "        parallel_1 --> search_web",
                "        parallel_1 --> search_documents",
                "        editor_review --> evaluate : after 6 hours",
                "        evaluate --> parallel_1",
                "        search_web --> merge_findings",
                "        search_documents --> merge_findings",
                "        merge_findings --> plan_loop_until",
                "        plan_loop_until --> [*] : s => s.Findings.Count >= 4, or pass 3",
                "        plan_loop_until --> plan : again",
                "    }",
                "    state \"generate-report\" as generate_report",
                "    [*] --> plan_loop",
                "    plan_loop --> generate_report : s => s.Findings.Count >= 4, or pass 3",
                "    generate_report --> [*]"),
            topology.ToMermaid());
        Assert.Equal(
            [new() { Id = "parallel#1", Kind = AgentPointKind.Fork, Group = "plan-loop" },
                new AgentTopologyPoint { Id = "plan-loop#until", Kind = AgentPointKind.Choice, Group = "plan-loop" }],
            topology.Points);
    }

    [Fact]
    public void AnUntilLabel_IsTheConditionsTextOnOneLine_AndAnExplicitLabelStaysAsWritten()
    {
        var edges = AgentGraph<Repeating.InquiryState>
            .Create("until-labels")
            .Repeat(loop => loop
                .Then<Repeating.SearchNode>()
                .Until(s =>
                    s.IsSufficient
                        && s.Searches > 1)
                .MaxIterations(2))
            .Repeat(
                loop => loop
                    .Then<Repeating.EvaluateNode>()
                    .Until(s => s.IsSufficient, label: "enough  said")
                    .MaxIterations(2))
            .Build()
            .Topology
            .Edges;

        Assert.Equal(
            ["s => s.IsSufficient && s.Searches > 1, or pass 2", "enough  said, or pass 2"],
            edges.Where(e => e.From.EndsWith("#until", StringComparison.Ordinal) && e.Label != "again").Select(e => e.Label));
    }

    [Fact]
    public void Build_RefusesALoopNamedLikeTheGroupOfAUse()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<Repeating.InquiryState>
            .Create("loop-like-a-use")
            .Use(Repeating.InquiryFragments.DeepSearch, name: "first")
            .Repeat(loop => loop.Then<Repeating.PlanNode>().MaxIterations(2), name: "first")
            .Build());

        Assert.Equal(
            ["Loop 'first' of Repeat(..., name: \"first\") has the prefix of Use(fragment 'deep-search', name: \"first\"), and the agent's chart " +
                "draws each as a group with that id. Give the loop another name: .Repeat(..., name: \"...\")."],
            refused.Problems);
    }

    [Fact]
    public void AChartStateId_NeverEndsInStartOrEnd_WhichMermaidGivesTheStartAndEndOfAGroup()
    {
        Assert.Equal(
            Chart(
                "%% agent suffix, version 1",
                "%% positions: deep/analyze-ticket, deep-end",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"deep (fragment)\" as deep {",
                "        state \"analyze-ticket\" as deep_analyze_ticket",
                "        [*] --> deep_analyze_ticket",
                "        deep_analyze_ticket --> [*]",
                "    }",
                "    state \"deep-end\" as deep_end_",
                "    [*] --> deep",
                "    deep --> deep_end_",
                "    deep_end_ --> [*]"),
            AgentGraph<SupportState>
                .Create("suffix")
                .Use(AgentFragment<SupportState>.Create("deep", f => f.Then<AnalyzeTicketNode>()))
                .Then<FinalizeNode>(name: "deep-end")
                .Build()
                .Topology
                .ToMermaid());
    }

    [Fact]
    public void ALoopNamedRoot_GetsAnotherChartId_BecauseMermaidCallsTheChartItselfRoot()
    {
        Assert.Equal(
            Chart(
                "%% agent root-loop, version 1",
                "%% positions: analyze-ticket, finalize",
                "stateDiagram-v2",
                "    direction LR",
                "    state \"root (loop)\" as root_ {",
                "        state \"analyze-ticket\" as analyze_ticket",
                "        state root_until <<choice>>",
                "        [*] --> analyze_ticket",
                "        analyze_ticket --> root_until",
                "        root_until --> [*] : pass 2",
                "        root_until --> analyze_ticket : again",
                "    }",
                "    state \"finalize\" as finalize",
                "    [*] --> root_",
                "    root_ --> finalize : pass 2",
                "    finalize --> [*]"),
            AgentGraph<SupportState>
                .Create("root-loop")
                .Repeat(loop => loop.Then<AnalyzeTicketNode>().MaxIterations(2), name: "root")
                .Then<FinalizeNode>()
                .Build()
                .Topology
                .ToMermaid());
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
                    .Complete()
                .When(s => s.Ticket == "d", label: "&lt;b&gt; & co")
                    .Complete())
            .Build()
            .Topology
            .ToMermaid();

        Assert.Contains("    branch_1 --> [*] : a#58; #34;b#34;#59; #35;c #123;d#125; #60;e> #91;f#93; 100#37; #92;g\n", chart);
        Assert.Contains("    branch_1 --> [*] : isDirection#32;#32;lr\n", chart);
        Assert.Contains("    branch_1 --> [*] : direction#160;TB\n", chart);
        Assert.Contains("    branch_1 --> [*] : #38;lt#59;b#38;gt#59; #38; co\n", chart);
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
    public void AChartStateId_IsNeverTheChartsOwnKeyword_InAnyCase()
    {
        var chart = AgentGraph<SupportState>
            .Create("diagram-names")
            .Then<AnalyzeTicketNode>(name: "stateDiagram")
            .Then<FinalizeNode>(name: "STATEDIAGRAM")
            .Build()
            .Topology
            .ToMermaid();

        Assert.Contains("    state \"stateDiagram\" as stateDiagram_\n", chart);
        Assert.Contains("    state \"STATEDIAGRAM\" as STATEDIAGRAM__2\n", chart);
        Assert.Contains("    stateDiagram_ --> STATEDIAGRAM__2\n", chart);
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
