using System.Text.Json;
using BackWave.Pro.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphTests
{
    private static SupportState Ticket(string text, Severity severity = Severity.Low) => new(text, severity, []);

    private static async Task<(AgentRun Run, SupportState? State)> RunAsync<TAgent>(AgentTestHost host, SupportState start)
        where TAgent : IAgent<SupportState>
    {
        var runId = await host.Agents.StartAsync<TAgent, SupportState>(start);
        await host.DrainAsync();
        var run = await host.Agents.GetRunAsync(runId);
        Assert.NotNull(run);
        return (run, run.Status == AgentRunStatus.Completed ? run.State.Deserialize(GraphTestJson.Default.SupportState) : null);
    }

    [Theory]
    [InlineData("db outage in eu-west", new[] { "analyze-ticket", "page-on-call", "finalize" }, new[] { "analyze", "page", "finalize" })]
    [InlineData("how do I reset my password", new[] { "analyze-ticket", "draft-response", "finalize" }, new[] { "analyze", "draft", "finalize" })]
    public async Task ASupportIntakeGraph_RunsItsPositionsInOrder_WithTheSlotsOfTheSameAgentClass(string text, string[] positions, string[] trail)
    {
        var host = new AgentTestHost();

        var (graph, graphState) = await RunAsync<SupportIntakeGraph>(host, Ticket(text));
        var (agentClass, classState) = await RunAsync<SupportIntakeClass>(host, Ticket(text));

        Assert.Equal(AgentRunStatus.Completed, graph.Status);
        Assert.Equal(positions, graph.History.Select(h => h.Node));
        Assert.Equal(trail, graphState!.Trail);
        Assert.Equal(AgentRunStatus.Completed, agentClass.Status);
        Assert.Equal(classState!.Trail, graphState.Trail);
        Assert.Equal((await host.SlotsAsync(agentClass.RunId)).Count, (await host.SlotsAsync(graph.RunId)).Count);
        Assert.Equal(positions.Length, (await host.SlotsAsync(graph.RunId)).Count);
    }

    [Fact]
    public async Task AFailArm_EndsTheRunFailed_WithTheReasonItReadsFromTheState()
    {
        var host = new AgentTestHost();

        var (run, _) = await RunAsync<SupportIntakeGraph>(host, Ticket("buy cheap spam now"));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("ticket 'buy cheap spam now' is spam", run.FailureReason);
        Assert.Equal(["analyze-ticket"], run.History.Select(h => h.Node));
    }

    [Fact]
    public void Build_TakesNameVersionCapabilitiesAndPositionIdsFromTheGraph()
    {
        var definition = (AgentDefinition<SupportState>)SupportIntakeGraph.Definition;

        Assert.Equal("support-intake", definition.Name);
        Assert.Equal(3, definition.Version);
        Assert.Equal(["customers.read", "tickets.update"], definition.Capabilities);
        Assert.Equal("analyze-ticket", definition.StartNode);
        Assert.Equal(["analyze-ticket", "page-on-call", "draft-response", "finalize"], definition.Nodes.Keys);
    }

    [Theory]
    [InlineData(typeof(AnalyzeTicketNode), "analyze-ticket")]
    [InlineData(typeof(HTTPFetchNode), "http-fetch")]
    [InlineData(typeof(SearchV2Node), "search-v2")]
    [InlineData(typeof(Node), "node")]
    [InlineData(typeof(Scorer<int>), "scorer")]
    [InlineData(typeof(Under_ScoreNode), "under_score")]
    [InlineData(typeof(ThinkStep), "think")]
    [InlineData(typeof(Step), "step")]
    [InlineData(typeof(ThinkStepNode), "think-step")]
    [InlineData(typeof(ThinkNodeStep), "think-node")]
    public void APositionId_IsTheStepTypeInKebabCase_WithoutOneNodeOrStepSuffix(Type step, string id)
        => Assert.Equal(id, PositionIds.Of(step));

    [Fact]
    public void Build_RefusesTwoStepsWhoseDefaultIdsCollide_AfterTheirSuffixesDrop()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("two-thinks")
            .Then<ThinkStep>()
            .Then<ThinkNode>()
            .Build());

        Assert.Equal(
            ["2 positions have the id 'think': Then<ThinkNode>(), Then<ThinkStep>(). Give one a name: .Then<ThinkStep>(name: \"...\")."],
            refused.Problems);
    }

    private static readonly StateAddress SomeState = StateAddress.Of(new byte[32], [1]);

    private static AgentDefinition ThinkerAfterARename(int version) => AgentGraph<SupportState>
        .Create("thinker")
        .Version(version)
        .Then<ReasonStep>()
        .Then<FinalizeNode>()
        .Build();

    [Fact]
    public void ARunThatAnEarlierVersionRoutedToARenamedStep_IsRefused_WithTheGraphFix()
    {
        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.RunNode("think", SomeState), ThinkerAfterARename(version: 2), routedBy: 1, attempt: 1, maxAttempts: 10));

        Assert.Equal(
            "Its next position 'think' is not in graph 'thinker' (version 2). The deployed graph has: reason, finalize. "
                + "Add .Moved(\"think\", \"<new id>\") to the graph to continue runs parked at it.",
            refused.Reason);
    }

    [Fact]
    public void ARunThatTheSameVersionRoutedToARenamedStep_IsRefusedOnItsLastAttempt_WithTheGraphFix()
    {
        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.RunNode("think", SomeState), ThinkerAfterARename(version: 1), routedBy: 1, attempt: 10, maxAttempts: 10));

        Assert.Equal(
            "Its next position 'think' is not in graph 'thinker' (version 1), and the step has used its 10 attempts. "
                + "The deployed graph has: reason, finalize. If a deploy added 'think', raise the graph's Version(...) in that deploy. "
                + "If a deploy renamed or removed it, add .Moved(\"think\", \"<new id>\") to the graph to continue runs parked at it.",
            refused.Reason);
    }

    [Fact]
    public void ARenamedStepThatKeepsItsOldId_TakesTheRunThatWasRoutedThere()
    {
        var renamed = AgentGraph<SupportState>.Create("thinker").Version(2).Then<ReasonStep>(name: "think").Build();

        Assert.Equal(
            new SlotWork.RunNode("think", SomeState),
            AgentRuns.Place(new SlotWork.RunNode("think", SomeState), renamed, routedBy: 1, attempt: 1, maxAttempts: 10));
    }

    [Theory]
    [InlineData(GraphRoutes.Completed)]
    [InlineData(GraphRoutes.Failed)]
    [InlineData("branch#1")]
    public void AnEdgeTargetThatIsNotAPosition_IsNeverAValidPositionId(string target)
        => Assert.False(PositionIds.IsValid(target));

    [Fact]
    public async Task ALeadingBranch_StartsAtARoutingPositionNamedStart_ThatRunsNoStep()
    {
        var host = new AgentTestHost();

        var (spam, spamState) = await RunAsync<TriageFirstGraph>(host, Ticket("spam", Severity.Spam));
        var (low, lowState) = await RunAsync<TriageFirstGraph>(host, Ticket("password"));

        Assert.Equal("start", TriageFirstGraph.Definition.StartNode);
        Assert.Equal(AgentRunStatus.Completed, spam.Status);
        Assert.Equal(["start"], spam.History.Select(h => h.Node));
        Assert.Empty(spamState!.Trail);
        Assert.Equal(["start", "analyze-ticket", "finalize"], low.History.Select(h => h.Node));
        Assert.Equal(["analyze", "finalize"], lowState!.Trail);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "start");
    }

    [Fact]
    public async Task AStepWithAName_RunsAgainAtASecondPosition_AndABranchNestsInAnArm()
    {
        var host = new AgentTestHost();

        var (outage, outageState) = await RunAsync<DraftTwiceGraph>(host, Ticket("outage"));
        var (spam, _) = await RunAsync<DraftTwiceGraph>(host, Ticket("spam"));
        var (low, lowState) = await RunAsync<DraftTwiceGraph>(host, Ticket("password"));

        Assert.Equal(["analyze-ticket", "draft-response", "draft-again", "page-on-call"], outage.History.Select(h => h.Node));
        Assert.Equal(["analyze", "draft", "draft", "page"], outageState!.Trail);
        Assert.Equal(AgentRunStatus.Failed, spam.Status);
        Assert.Equal("only an outage is not low", spam.FailureReason);
        Assert.Equal(["analyze-ticket", "draft-response", "draft-again", "finalize"], low.History.Select(h => h.Node));
        Assert.Equal(["analyze", "draft", "draft", "finalize"], lowState!.Trail);
    }

    [Fact]
    public async Task ARouteThatThrows_FailsTheRunAtOnce_WithoutARetry()
    {
        var host = new AgentTestHost();

        var (run, _) = await RunAsync<ThrowingRouteGraph>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal(
            "The route after position 'analyze-ticket' threw, and the run fails without a retry, because a route reads only " +
            "the committed state. InvalidOperationException: the condition read a missing field",
            run.FailureReason);
        Assert.Equal([("analyze-ticket", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task ARoute_ReadsTheCommittedState_SoAMemberTheSerializerSkipsReadsItsDefault()
    {
        var host = new AgentTestHost();

        var (run, state) = await RunAsync<IgnoredFlagGraph>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["flag", "finalize"], state!.Trail);
        Assert.Equal(["flag", "finalize"], run.History.Select(h => h.Node));
    }

    [Fact]
    public async Task AStepThatReturnsNull_FailsTheRunAtOnce()
    {
        var host = new AgentTestHost();

        var (run, _) = await RunAsync<NullStepGraph>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("Step NullNode of position 'null' returned null. A step returns the new state.", run.FailureReason);
        Assert.Equal([("null", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task AStepThatThrows_IsRetried_AndItsRouteRunsOnTheAttemptThatCommits()
    {
        var host = new AgentTestHost();

        var (run, state) = await RunAsync<FlakyGraph>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["flaky", "finalize"], run.History.Select(h => h.Node));
        Assert.Equal(["flaky", "finalize"], state!.Trail);
        Assert.Equal([("flaky", 1), ("flaky", 2), ("finalize", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task ALastStepThatDeadLetters_CountsAsANodeExecution_LikeItsHistory()
    {
        var host = new AgentTestHost(maxAttempts: 1);

        var (run, _) = await RunAsync<FlakyLastGraph>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal(["finalize", "flaky"], run.History.Select(h => h.Node));
        Assert.Equal(2, run.Totals.NodeExecutions);
    }

    [Fact]
    public void Add_RegistersEveryStepOfTheGraphAsScoped_AndKeepsAStepTheAppRegisteredFirst()
    {
        var services = new ServiceCollection().AddSingleton<NodeLog>().AddSingleton<FinalizeNode>();

        services.UseAgents(agents => agents.Add<SupportIntakeGraph>(o => o.Json(GraphTestJson.Default)));

        Assert.All(
            new[] { typeof(AnalyzeTicketNode), typeof(PageOnCallNode), typeof(DraftResponseNode) },
            step => Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == step).Lifetime));
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(FinalizeNode)).Lifetime);
    }

    [Fact]
    public void Add_ThrowsTheGraphsProblems_NotATypeInitializationException()
    {
        var services = new ServiceCollection();

        var refused = Assert.Throws<InvalidAgentGraphException>(
            () => services.UseAgents(agents => agents.Add<BrokenGraph>(o => o.Json(GraphTestJson.Default))));

        Assert.Equal("broken", refused.Agent);
        Assert.Single(refused.Problems);
    }

    [Fact]
    public void Build_RefusesEveryProblemAtOnce_InOneMessage()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("support intake")
            .Version(0)
            .Requires("tickets update")
            .Then<DraftResponseNode>()
            .Then<DraftResponseNode>()
            .Then<FinalizeNode>()
            .Then<FinalizeNode>()
            .Then<PageOnCallNode>(name: "page/on-call")
            .Build());

        Assert.Equal(
        [
            "The agent name 'support intake' is not 1 to 128 visible ASCII characters with no space.",
            "Version is 0. A version is 1 or more.",
            "Capability 'tickets update' is not 1 to 128 visible ASCII characters with no space.",
            "2 positions have the id 'draft-response': Then<DraftResponseNode>(), Then<DraftResponseNode>(). " +
                "Give one a name: .Then<DraftResponseNode>(name: \"...\").",
            "2 positions have the id 'finalize': Then<FinalizeNode>(), Then<FinalizeNode>(). Give one a name: .Then<FinalizeNode>(name: \"...\").",
            "Position id 'page/on-call' of Then<PageOnCallNode>(\"page/on-call\") is not valid. An id is 1 to 64 characters of ASCII " +
                "letters, digits, '-', and '_', and starts with a letter. Give it a name: .Then<PageOnCallNode>(name: \"...\").",
        ],
            refused.Problems);
        Assert.Equal("support intake", refused.Agent);
        Assert.StartsWith("The graph of agent 'support intake' has 6 problems:" + Environment.NewLine + "- The agent name", refused.Message);
        Assert.All(refused.Problems, problem => Assert.Contains(problem, refused.Message));
    }

    [Fact]
    public void Build_RefusesAnEmptyGraph()
        => Assert.Equal(
            ["The graph has no steps. Add one with Then<TStep>()."],
            Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>.Create("empty").Build()).Problems);

    [Fact]
    public void Build_RefusesABranchWithNoArms_AnEmptyArm_AndArmsAfterOtherwise()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("bad-branches")
            .Then<AnalyzeTicketNode>()
            .Branch(_ => { })
            .Branch(branch => branch
                .When(s => s.Severity == Severity.Outage)
                .Otherwise()
                    .Then<DraftResponseNode>()
                .Otherwise()
                    .Then<PageOnCallNode>()
                .When(s => s.Severity == Severity.Spam, label: "spam")
                    .Complete())
            .Then<FinalizeNode>()
            .Build());

        Assert.Equal(
        [
            "A Branch has no arms. Add one with When(...) or Otherwise().",
            "The arm When(s => s.Severity == Severity.Outage) of a Branch is empty. Add a step to it, or end it with Complete() or Fail(...).",
            "A Branch has two Otherwise() arms. Keep one.",
            "A Branch has the arm When(spam) after Otherwise(). Move it before Otherwise(), which takes every state the arms before it do not.",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesAStepAfterAnArmsEnd_AndAPositionNoRouteReaches()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("dead-ends")
            .Then<AnalyzeTicketNode>()
            .Branch(branch =>
            {
                var outage = branch.When(s => s.Severity == Severity.Outage);
                outage.Complete();
                outage.Then<PageOnCallNode>();
                branch.Otherwise().Fail(_ => "not an outage");
            })
            .Then<FinalizeNode>()
            .Build());

        Assert.Equal(
        [
            "The arm When(s => s.Severity == Severity.Outage) of a Branch has a step or a second end after its Complete() or Fail(...). Nothing after the end of an arm runs.",
            "No route reaches position 'finalize' of Then<FinalizeNode>(), because every arm of a Branch before it ends the run. Remove it, or let an arm go on.",
        ],
            refused.Problems);
    }

    [Fact]
    public void ARoutingStartPosition_SharesItsIdRule_WithAStepNamedStart()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<SupportState>
            .Create("two-starts")
            .Branch(branch => branch.When(s => s.Severity == Severity.Spam).Complete())
            .Then<FinalizeNode>(name: "start")
            .Build());

        Assert.Equal(
            ["2 positions have the id 'start': Then<FinalizeNode>(\"start\"), the routing position before the first Branch. " +
                "Give one a name: .Then<FinalizeNode>(name: \"...\")."],
            refused.Problems);
    }

    [Fact]
    public async Task ARoute_CarriesTheCursorOfTheSlotThatRunsIt_FromAStep_ThroughABranch_AndFromTheStartPosition()
    {
        var definition = AgentGraph<SupportState>
            .Create("cursor-carry")
            .Branch(branch => branch
                .When(s => s.Ticket.Contains("outage", StringComparison.Ordinal))
                    .Then<PageOnCallNode>())
            .Then<FinalizeNode>()
            .Build();
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in definition.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var cursor = RouteCursor.Empty.With("outer", 2).With("inner", 1);
        AgentContext At(string node) => new(Guid.NewGuid(), Guid.NewGuid(), 1, node, CancellationToken.None)
        {
            Cursor = cursor,
            Json = GraphTestJson.Default.Options,
        };

        var fromStart = await definition.Nodes["start"](provider, Ticket("db outage"), At("start"));
        var fromStep = await definition.Nodes["page-on-call"](provider, Ticket("db outage"), At("page-on-call"));

        Assert.Equal(cursor, Assert.IsType<NodeResult<SupportState>.Continue>(fromStart).Cursor);
        Assert.Equal(cursor, Assert.IsType<NodeResult<SupportState>.Continue>(fromStep).Cursor);
    }

    [Fact]
    public void TheGraphModel_LabelsEachEdge_WithItsArm()
    {
        var model = AgentGraph<SupportState>
            .Create("support-intake")
            .Then<AnalyzeTicketNode>()
            .Branch(branch => branch
                .When(s => s.Severity == Severity.Outage)
                    .Then<PageOnCallNode>()
                .When(s => s.Severity == Severity.Spam, label: "spam")
                    .Fail(s => "spam")
                .Otherwise()
                    .Then<DraftResponseNode>())
            .Then<FinalizeNode>()
            .Compile();

        Assert.Equal(
        [
            new GraphEdge("analyze-ticket", "branch#1", null),
            new GraphEdge("branch#1", "page-on-call", "s => s.Severity == Severity.Outage"),
            new GraphEdge("branch#1", "[fail]", "spam"),
            new GraphEdge("branch#1", "draft-response", "otherwise"),
            new GraphEdge("page-on-call", "finalize", null),
            new GraphEdge("draft-response", "finalize", null),
            new GraphEdge("finalize", "[complete]", null),
        ],
            model.Edges);
        Assert.All(model.Positions, p => Assert.NotNull(p.Step));
    }
}

public sealed class HTTPFetchNode : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class SearchV2Node : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class Node : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class Scorer<T> : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class Under_ScoreNode : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ThinkStep : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ThinkNode : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class Step : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ThinkStepNode : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ThinkNodeStep : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ReasonStep : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context) => ValueTask.FromResult(state);
}
