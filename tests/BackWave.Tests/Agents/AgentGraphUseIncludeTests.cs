using System.Text.Json;
using BackWave.Pro.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents.UseAndInclude;

public sealed class AgentGraphUseIncludeTests
{
    private static readonly StateAddress SomeState = StateAddress.Of(new byte[32], [1]);

    private static async Task<AgentRun> RunAsync<TAgent, TState>(AgentTestHost host, TState start)
        where TAgent : IAgent<TState>
    {
        var runId = await host.Agents.StartAsync<TAgent, TState>(start);
        await host.DrainAsync();
        return (await host.Agents.GetRunAsync(runId))!;
    }

    [Fact]
    public async Task AFragmentUsedTwice_RunsItsPositionsUnderEachPrefix_InOneRun()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<DeepResearchGraph, ResearchState>(host, new ResearchState("durable agents", 0, []));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["plan", "deep-search/search", "deep-search/search-again", "deep-search/evaluate", "critique", "second-pass/search", "second-pass/evaluate", "generate-report"],
            run.History.Select(h => h.Node));
        Assert.Equal(
            ["plan", "search 1", "search 2", "evaluate", "critique", "search 3", "evaluate", "report"],
            run.State.Deserialize(AgentTestJson.Default.ResearchState)!.Notes);
        Assert.Equal(run.History.Count, (await host.SlotsAsync(run.RunId)).Count);
    }

    [Fact]
    public void FragmentsNest_AndTheirPrefixesAddUp()
    {
        var definition = (AgentDefinition<ResearchState>)AgentGraph<ResearchState>
            .Create("nested")
            .Use(ResearchFragments.Outer)
            .Then<GenerateReportNode>()
            .Build();

        Assert.Equal("outer/plan", definition.StartNode);
        Assert.Equal(
            ["outer/plan", "outer/deep-search/search", "outer/deep-search/search-again", "outer/deep-search/evaluate", "generate-report"],
            definition.Nodes.Keys);
    }

    [Fact]
    public void TwoBlocksUnderOnePrefix_AreRefusedOnce_WithTheFix()
    {
        var triage = AgentFragment<SupportState>.Create("triage", f => f.Then<AnalyzeTicketNode>());

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<ResearchState>
            .Create("clash")
            .Use(ResearchFragments.DeepSearch)
            .Use(ResearchFragments.DeepSearch)
            .Build());
        var mixed = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("mixed-clash")
            .Use(triage)
            .Include<TriageRouter>("triage")
            .Build());

        Assert.Equal(
            ["2 blocks put their positions under the prefix 'deep-search': Use(fragment 'deep-search'), Use(fragment 'deep-search'). " +
                "Give each its own name: .Use(fragment, name: \"...\") or .Include<TAgent>(\"...\")."],
            refused.Problems);
        Assert.Equal(
            ["2 blocks put their positions under the prefix 'triage': Include<TriageRouter>(\"triage\"), Use(fragment 'triage'). " +
                "Give each its own name: .Use(fragment, name: \"...\") or .Include<TAgent>(\"...\")."],
            mixed.Problems);
    }

    [Fact]
    public void ANodeOfAnIncludeThatIsTooLongWithItsPrefixes_IsRefused_WithTheFixThatAppliesToAnIncludedNode()
    {
        var prefix = new string('t', 56);

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("long-include")
            .Include<TriageRouter>(prefix)
            .Build());

        Assert.Equal(
            [.. new[] { ("Classify", 65), ("PageOnCall", 67) }.Select(node =>
                $"Position id '{prefix}/{node.Item1}' of node {node.Item1} of Include<TriageRouter>(\"{prefix}\") is {node.Item2} characters. " +
                "An id with the prefixes of its fragments and includes is at most 64 characters. " +
                "Shorten the prefix of the include or the name of a fragment around it, or rename the node in its agent class.")],
            refused.Problems);
    }

    [Fact]
    public void AGraphThatStartsWithAFragmentThatStartsWithABranch_NamesItsRoutingStartPosition_ByTheUse()
    {
        var spam = AgentFragment<SupportState>.Create("spam-gate", f => f
            .Branch(branch => branch.When(s => s.Severity == Severity.Spam).Complete()));

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("fragment-start")
            .Use(spam)
            .Then<FinalizeNode>(name: "start")
            .Build());

        Assert.Equal(
            ["2 positions have the id 'start': Then<FinalizeNode>(\"start\"), the routing position before the first Use. " +
                "Give one a name: .Then<FinalizeNode>(name: \"...\")."],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesEveryProblemOfItsFragmentsAndIncludes_InOneMessage()
    {
        var emptyArm = AgentFragment<SupportState>.Create("branchy", f => f
            .Then<AnalyzeTicketNode>()
            .Branch(branch => branch.When(s => s.Severity == Severity.Outage, label: "outage")));
        var longName = new string('a', 60);

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("bad-blocks")
            .Use(AgentFragment<SupportState>.Create("deep search", f => f.Then<DraftResponseNode>()))
            .Use(AgentFragment<SupportState>.Create("drafts", f => f.Then<PageOnCallNode>(name: "page/on-call")))
            .Use(AgentFragment<SupportState>.Create(longName, f => f.Then<FinalizeNode>()))
            .Use(AgentFragment<SupportState>.Create("empty", _ => { }))
            .Use(emptyArm)
            .Use(emptyArm, name: "branchy-again")
            .Include<TriageRouter>("tri age")
            .Include<SupportIntakeGraph>("intake")
            .Include<OddNamesAgent>("odd")
            .Include<MismatchedAgent>("mismatch")
            .Build());

        const string rule = "An id is 1 to 64 characters of ASCII letters, digits, '-', and '_', and starts with a letter.";
        Assert.Equal(
        [
            $"The name 'deep search' of Use(fragment 'deep search') is not valid. {rule} Pass a valid one: .Use(fragment, name: \"...\").",
            "Fragment 'empty' has no steps. Add one with Then<TStep>().",
            "In fragment 'branchy': The arm When(outage) of a Branch is empty. Add a step to it, or end it with Complete() or Fail(...).",
            $"The prefix 'tri age' of Include<TriageRouter>(\"tri age\") is not valid. {rule} Pass a valid one: .Include<TriageRouter>(\"...\").",
            "Include<SupportIntakeGraph>(\"intake\") includes a graph agent, and Include takes an agent class. " +
                "Write the graph's steps as an AgentFragment and add it with Use(fragment), or start the graph as a child run.",
            $"Node '_start' of Include<OddNamesAgent>(\"odd\") is not a valid position id. {rule} " +
                "Rename node _start of OddNamesAgent, or start OddNamesAgent as a child run.",
            "Include<MismatchedAgent>(\"mismatch\") includes agent MismatchedAgent, which keeps its state as RouteState, not SupportState. " +
                "Include an agent class over SupportState, or start MismatchedAgent as a child run.",
            $"Position id 'drafts/page/on-call' of Then<PageOnCallNode>(\"page/on-call\") is not valid. {rule} Give it a name: .Then<PageOnCallNode>(name: \"...\").",
            $"Position id '{longName}/finalize' of Then<FinalizeNode>() is 69 characters. An id with the prefixes of its fragments and includes is at most 64 " +
                "characters. Give it a shorter name with .Then<FinalizeNode>(name: \"...\"), or shorten the name of a fragment or include around it.",
        ],
            refused.Problems);
    }

    [Theory]
    [InlineData("db outage in eu-west", new[] { "analyze-ticket", "triage/Classify", "triage/PageOnCall", "finalize" }, new[] { "analyze", "classify", "page", "finalize" })]
    [InlineData("how do I reset my password", new[] { "analyze-ticket", "triage/Classify", "finalize" }, new[] { "analyze", "classify", "finalize" })]
    public async Task AnIncludedClass_RoutesByItsOwnCodeInsideItsPrefix_AndItsCompleteGoesOnWithTheGraph(string text, string[] positions, string[] trail)
    {
        var host = new AgentTestHost();

        var run = await RunAsync<TriagedIntakeGraph, SupportState>(host, new SupportState(text, Severity.Low, []));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(positions, run.History.Select(h => h.Node));
        Assert.Equal(trail, run.State.Deserialize(GraphTestJson.Default.SupportState)!.Trail);
        Assert.Equal(positions.Length, (await host.SlotsAsync(run.RunId)).Count);
        Assert.Contains(("triage/Classify", 1), host.Log.Runs);
    }

    [Fact]
    public async Task AnIncludedClassThatFails_FailsTheRun_WithItsReason()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<TriagedIntakeGraph, SupportState>(host, new SupportState("buy cheap spam now", Severity.Low, []));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("ticket 'buy cheap spam now' is spam", run.FailureReason);
        Assert.Equal(["analyze-ticket", "triage/Classify"], run.History.Select(h => h.Node));
    }

    [Fact]
    public void AnInclude_KeepsTheClassNodeNamesUnderItsPrefix_MovesItsMoves_AndRegistersTheClass()
    {
        var definition = (AgentDefinition<SupportState>)TriagedIntakeGraph.Definition;
        var services = new ServiceCollection();

        services.UseAgents(agents => agents.Add<TriagedIntakeGraph>(o => o.Json(GraphTestJson.Default)));

        Assert.Equal(["analyze-ticket", "triage/Classify", "triage/PageOnCall", "finalize"], definition.Nodes.Keys);
        Assert.Equal(new Dictionary<string, string> { ["triage/Page"] = "triage/PageOnCall" }, definition.Moved);
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == typeof(TriageRouter)).Lifetime);
        Assert.Equal(
            new SlotWork.RunNode("triage/PageOnCall", SomeState),
            AgentRuns.Place(new SlotWork.RunNode("triage/Page", SomeState), definition, routedBy: 1, attempt: 1, maxAttempts: 10));
    }

    [Fact]
    public async Task AnIncludedNodeThatRoutesToANodeItsClassLacks_FailsTheRun_AndNeverReachesTheGraphsPositionOfThatName()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<ShapesGraph, SupportState>(host, new SupportState("nowhere", Severity.Low, []));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("Node 'shapes/Pick' returned an invalid result. It routes to 'finalize', which is not a node of agent 'shapes'.", run.FailureReason);
        Assert.Equal(["shapes/Pick"], run.History.Select(h => h.Node));
    }

    [Fact]
    public void AGraphThatIncludesItself_IsRefused_WithTheFix()
    {
        var services = new ServiceCollection();

        var refused = Assert.Throws<InvalidAgentGraphException>(
            () => services.UseAgents(agents => agents.Add<SelfIncludingGraph>(o => o.Json(GraphTestJson.Default))));

        Assert.Equal(
            ["Include<SelfIncludingGraph>(\"again\") includes SelfIncludingGraph, whose Definition is not built yet, as in a graph that includes itself. " +
                "Include takes an agent class. Write the graph's steps as an AgentFragment and add it with Use(fragment), or start the graph as a child run."],
            refused.Problems);
    }

    [Fact]
    public void ARunAtAPrefixedPositionADeployRemoved_IsRefusedOnItsLastAttempt_WithTheFixForAFragmentOrAnInclude()
    {
        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.RunNode("triage/Escalate", SomeState), TriagedIntakeGraph.Definition, routedBy: 1, attempt: 10, maxAttempts: 10));

        Assert.EndsWith(
            "If a deploy renamed or removed it, add .Moved(\"triage/Escalate\", \"<new id>\") to the graph to continue runs parked at it.",
            refused.Reason);
    }

    [Fact]
    public async Task TheSameClassIncludedTwice_RunsAtEachPrefix_WithItsOwnMoves()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<TwiceTriagedGraph, SupportState>(host, new SupportState("db outage", Severity.Outage, []));

        Assert.Equal("first/Classify", TwiceTriagedGraph.Definition.StartNode);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["first/Classify", "first/PageOnCall", "draft-response", "second/Classify", "second/PageOnCall", "finalize"],
            run.History.Select(h => h.Node));
        Assert.Equal(
            new Dictionary<string, string> { ["first/Page"] = "first/PageOnCall", ["second/Page"] = "second/PageOnCall" },
            TwiceTriagedGraph.Definition.Moved);
    }

    [Fact]
    public async Task AnIncludedNodeThatProposesAnEffect_IsGovernedByTheCapabilitiesItsClassDeclares()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<RefundDeskGraph, RefundState>(host, new RefundState("order-7", 40m));

        Assert.Equal(["payments.refund"], RefundDeskGraph.Definition.Capabilities);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["refund/Propose", "refund/Report", "wrap-up"], run.History.Select(h => h.Node));
        Assert.StartsWith("succeeded ", run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome);
        var refund = Assert.Single(host.Ledger.Refunds).Value;
        Assert.Equal(("order-7", 40m), (refund.OrderId, refund.Amount));
    }

    [Fact]
    public async Task ALoopEndRightAfterAnInclude_WhoseUntilThrows_NamesTheLoopEndInTheFailure()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<IncludedLoopEndGraph, SupportState>(host, new SupportState("login", Severity.Low, []));

        Assert.Equal(
            (AgentRunStatus.Failed, "The end of loop 'triage-loop' after position 'triage/Classify' threw, and the run fails without a retry, " +
                "because a route reads only the committed state. InvalidOperationException: ticket 'login' has no order"),
            (run.Status, run.FailureReason));
    }

    [Fact]
    public async Task AnIncludedNodeThatStartsAChild_FoldsTheChildsEnd_AndGoesOnWithTheGraph()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<GuardianDeskGraph, GuardianState>(host, new GuardianState("complete"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["guard/Start", "guard/Merge", "wrap-up"], run.History.Select(h => h.Node));
        Assert.Equal("completed done", run.State.Deserialize(ChildTestJson.Default.GuardianState)!.Outcome);
    }

    [Fact]
    public async Task AnIncludedClassWithAFanOut_RunsItsBranchesAndJoinInsideThePrefix_AsTheClassDoes()
    {
        var host = new AgentTestHost();

        var survey = await RunAsync<SurveyAgent, SurveyState>(host, new SurveyState("", []));
        var desk = await RunAsync<SurveyDeskGraph, SurveyState>(host, new SurveyState("", []));

        Assert.Equal(AgentRunStatus.Completed, desk.Status);
        Assert.Equal(
            [.. survey.History.Select(h => ($"survey/{h.Node}", h.Branch)), ("wrap-up", null)],
            desk.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(
            survey.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found,
            desk.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found);
    }

    [Fact]
    public async Task AnIncludedDelay_WaitsAndWakesAtThePrefixedNode()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SleeperDeskGraph, RouteState>(new RouteState("start"));
        await host.Harness.RunDueAsync();

        var asleep = (await host.Agents.GetRunAsync(runId))!;
        await host.Harness.AdvanceAsync(SleeperAgent.Nap);
        var awake = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal(AgentWaitReason.Delay, asleep.Wait!.Reason);
        Assert.Equal(["nap/Wake"], asleep.Pending.Select(h => h.Node));
        Assert.Equal(AgentRunStatus.Completed, awake.Status);
        Assert.Equal(["nap/Sleep", "nap/Wake", "wrap-up"], awake.History.Select(h => h.Node));
        Assert.Equal("slept and woke", awake.State.Deserialize(AgentTestJson.Default.RouteState)!.Path);
    }

    [Fact]
    public async Task AnIncludedNode_ReTargetsEachResultIntoItsPrefix_WithTheCursorItRanWith()
    {
        var definition = (AgentDefinition<SupportState>)ShapesGraph.Definition;
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in definition.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var cursor = RouteCursor.Empty.With("outer", 2);
        async Task<NodeResult<SupportState>> PickAsync(string ticket, string? branch = null) => await definition.Nodes["shapes/Pick"](
            provider,
            new SupportState(ticket, Severity.Low, []),
            new AgentContext(Guid.NewGuid(), Guid.NewGuid(), 1, "shapes/Pick", CancellationToken.None)
            {
                Cursor = cursor,
                Branch = branch,
                Json = GraphTestJson.Default.Options,
            });

        var next = Assert.IsType<NodeResult<SupportState>.Continue>(await PickAsync("continue"));
        var delay = Assert.IsType<NodeResult<SupportState>.Delay>(await PickAsync("delay"));
        var until = Assert.IsType<NodeResult<SupportState>.Delay>(await PickAsync("delay-until"));
        var effect = Assert.IsType<NodeResult<SupportState>.Effect>(await PickAsync("effect"));
        var child = Assert.IsType<NodeResult<SupportState>.StartChild>(await PickAsync("child"));
        var fanOut = Assert.IsType<NodeResult<SupportState>.FanOut>(await PickAsync("fan-out"));
        var suspend = Assert.IsType<NodeResult<SupportState>.Suspend>(await PickAsync("suspend"));
        var fail = Assert.IsType<NodeResult<SupportState>.Fail>(await PickAsync("fail"));
        var nowhere = await Assert.ThrowsAsync<InvalidNodeResultException>(() => PickAsync("nowhere"));
        var completed = Assert.IsType<NodeResult<SupportState>.Continue>(await PickAsync("complete"));
        var branchEnd = Assert.IsType<NodeResult<SupportState>.Complete>(await PickAsync("complete", branch: "pick"));

        Assert.All(
            new[] { next, delay.Then, until.Then, effect.Then, child.Then, fanOut.Then },
            then => Assert.Equal(("shapes/Done", cursor), (then.Node, then.Cursor)));
        Assert.Equal(TimeSpan.FromHours(1), delay.For);
        Assert.Equal(ShapesAgent.Noon, until.Until);
        Assert.Equal("payments.refund", effect.Name);
        Assert.Equal(typeof(WardAgent), child.Agent);
        Assert.Equal(
            [("one", "shapes/Done", RouteCursor.Empty), ("two", "shapes/Done", RouteCursor.Empty)],
            fanOut.Branches.Select(b => (b.Key, b.Value.Node, b.Value.Cursor)));
        Assert.Equal(("approve", TimeSpan.FromHours(2)), (suspend.WaitKey, suspend.Timeout));
        Assert.Equal("the ticket is unreadable", fail.Reason);
        Assert.Equal("It routes to 'finalize', which is not a node of agent 'shapes'.", nowhere.Message);
        Assert.Equal(("finalize", cursor), (completed.Node, completed.Cursor));
        Assert.Equal("complete", branchEnd.State.Ticket);
    }
}
