using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents.Repeating;

public sealed class AgentGraphRepeatTests
{
    private static InquiryState Inquiry(int sufficientAfter) => new(sufficientAfter, []);

    private static DeskState Ticket(decimal amount) => new("order-1", amount, []);

    private static async Task<AgentRun> RunAsync(AgentTestHost host, Guid runId) => (await host.Agents.GetRunAsync(runId))!;

    private static IEnumerable<string> Nodes(AgentRun run) => run.History.Select(h => h.Node);

    private static T StateOf<T>(AgentRun run, JsonTypeInfo<T> json) => run.State.Deserialize(json)!;

    private static async Task<IReadOnlyList<Guid>> SegmentsOfAsync(AgentTestHost host, Guid runId)
        => await ((IRunIndexStore)host.Harness.Store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 100);

    private static IEnumerable<string> Passes(int passes, params string[] body) => Enumerable.Repeat(body, passes).SelectMany(nodes => nodes);

    private const int RunawayLoopGuard = 100;

    private static AgentTestHost Host(bool rollOver = false, int maxAttempts = 3, int maxNodeExecutions = RunawayLoopGuard) => new(
        maxAttempts: maxAttempts,
        gates: AgentTestHost.AllowEverything,
        governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>(
                "refund-approval",
                r => r.Effect.Amount <= 50m || r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("a refund over 50.00 needs a person")),
        agentOptions: (_, options) => options.Limits(limits =>
        {
            limits.NodesPerSegment = rollOver ? 1 : limits.NodesPerSegment;
            limits.MaxNodeExecutions = maxNodeExecutions;
        }));

    [Theory]
    [InlineData(2, true, new[] { "plan", "search", "evaluate", "search", "evaluate", "generate-report" })]
    [InlineData(99, false, new[] { "plan", "search", "evaluate", "search", "evaluate", "search", "evaluate", "generate-report" })]
    public async Task TheResearchLoop_ExitsByUntilAfter6NodeExecutions_OrByMaxIterations3After8(int sufficientAfter, bool sufficient, string[] history)
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<ResearchLoopGraph, InquiryState>(Inquiry(sufficientAfter));

        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(history, Nodes(run));
        Assert.Equal(history, host.Log.Runs.Select(r => r.Node));
        Assert.Equal(sufficient, StateOf(run, RepeatTestJson.Default.InquiryState).IsSufficient);
    }

    [Fact]
    public async Task TheShipmentWatch_ChecksEveryHour_AndFailsAfter24Checks_WhenTheShipmentNeverArrives()
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<ShipmentWatchGraph, ShipmentState>(new ShipmentState("order-7", DeliveredAt: null));
        var started = host.Harness.Now;
        await host.Harness.RunDueAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Delay, started + ShipmentWatchGraph.Interval), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.Until));
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(30));

        var run = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Failed, "order order-7: not delivered"), (run.Status, run.FailureReason));
        Assert.Equal(Enumerable.Repeat("check-shipment", 24), Nodes(run));
        Assert.Equal(
            Enumerable.Range(0, 24).Select(hour => $"check {hour + 1} at {started + TimeSpan.FromHours(hour):O}"),
            host.Log.Notes);
    }

    [Fact]
    public async Task TheShipmentWatch_StopsAtTheCheckThatFindsItDelivered_AndCompletes()
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<ShipmentWatchGraph, ShipmentState>(new ShipmentState("order-7", DeliveredAt: 5));

        await host.Harness.AdvanceAsync(TimeSpan.FromHours(30));

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(Enumerable.Repeat("check-shipment", 5), Nodes(run));
        Assert.Equal((5, "delivered"), (StateOf(run, RepeatTestJson.Default.ShipmentState).Checks, StateOf(run, RepeatTestJson.Default.ShipmentState).Status));
    }

    [Fact]
    public void AGraphThatStartsWithALoop_StartsAtTheLoopsFirstPosition_WithNoRoutingPosition()
    {
        Assert.Equal("check-shipment", ShipmentWatchGraph.Definition.StartNode);
        Assert.Equal(["check-shipment"], ((AgentDefinition<ShipmentState>)ShipmentWatchGraph.Definition).Nodes.Keys);
        Assert.Equal("write-draft", RevisionLoopGraph.Definition.StartNode);
        Assert.Equal("refund-agent", ChildLoopGraph.Definition.StartNode);
    }

    public enum Carrier
    {
        Step,
        Every,
        WaitAndTimeoutPath,
        ProposalWithApproval,
        Child,
        Parallel,
    }

    public static TheoryData<Carrier, bool> Carriers()
    {
        var data = new TheoryData<Carrier, bool>();
        foreach (var carrier in Enum.GetValues<Carrier>())
        {
            data.Add(carrier, false);
            data.Add(carrier, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Carriers))]
    public async Task TheLoopsPassCount_SurvivesWhatTheBodyWaitsFor_AndANewSegment_AndTheLoopRunsExactlyItsCap(Carrier carrier, bool rollOver)
    {
        var host = Host(rollOver);
        var runId = carrier switch
        {
            Carrier.Step => await host.Agents.StartAsync<ResearchLoopGraph, InquiryState>(Inquiry(99)),
            Carrier.Every => await host.Agents.StartAsync<ShipmentWatchGraph, ShipmentState>(new ShipmentState("order-7", DeliveredAt: null)),
            Carrier.WaitAndTimeoutPath => await host.Agents.StartAsync<RevisionLoopGraph, DraftState>(new DraftState("launch", [])),
            Carrier.ProposalWithApproval => await host.Agents.StartAsync<RefundLoopGraph, DeskState>(Ticket(120m)),
            Carrier.Child => await host.Agents.StartAsync<ChildLoopGraph, DeskState>(Ticket(40m)),
            Carrier.Parallel => await host.Agents.StartAsync<ParallelLoopGraph, FindingsState>(new FindingsState("loops", null, [], [])),
            _ => throw new ArgumentOutOfRangeException(nameof(carrier)),
        };

        await DriveAsync(host, runId, carrier);

        var run = await RunAsync(host, runId);
        var (status, history) = Expected(carrier);
        Assert.True(status == run.Status, $"The run is {run.Status}: {run.FailureReason}. History: {string.Join(", ", Nodes(run))}");
        Assert.Equal(history, run.History.Where(h => h.Branch is null).Select(h => h.Node));
        Assert.Equal(rollOver, (await SegmentsOfAsync(host, runId)).Count > 1);
        switch (carrier)
        {
            case Carrier.WaitAndTimeoutPath:
                Assert.Equal(["write", "rejected", "write", "escalate", "write", "rejected", "archive"], StateOf(run, GraphDurableTestJson.Default.DraftState).Trail);
                break;
            case Carrier.ProposalWithApproval:
                Assert.Equal(3, host.Ledger.Refunds.Count());
                Assert.Equal(Passes(3, "take", "fold").Append("close"), StateOf(run, GraphDurableTestJson.Default.DeskState).Trail);
                break;
            case Carrier.Child:
                Assert.Equal(3, host.Ledger.Refunds.Count());
                Assert.Equal(Passes(3, "fold").Append("close"), StateOf(run, GraphDurableTestJson.Default.DeskState).Trail);
                break;
            case Carrier.Parallel:
                Assert.Equal(Passes(3, "search-web", "search-documents").Order(StringComparer.Ordinal),
                    run.History.Where(h => h.Branch is not null).Select(h => h.Node).Order(StringComparer.Ordinal));
                break;
        }
    }

    private static (AgentRunStatus Status, IEnumerable<string> History) Expected(Carrier carrier) => carrier switch
    {
        Carrier.Step => (AgentRunStatus.Completed, ["plan", .. Passes(3, "search", "evaluate"), "generate-report"]),
        Carrier.Every => (AgentRunStatus.Failed, Passes(24, "check-shipment")),
        Carrier.WaitAndTimeoutPath => (AgentRunStatus.Completed,
        [
            "write-draft", "editor-review", "editor-review",
            "write-draft", "editor-review", "editor-review", "escalate",
            "write-draft", "editor-review", "editor-review",
            "archive",
        ]),
        Carrier.ProposalWithApproval => (AgentRunStatus.Completed, [.. Passes(3, "take-ticket", "issue-refund", "issue-refund"), "close-ticket"]),
        Carrier.Child => (AgentRunStatus.Completed, [.. Passes(3, "refund-agent", "refund-agent"), "close-ticket"]),
        Carrier.Parallel => (AgentRunStatus.Completed, [.. Passes(3, "plan", "merge-findings"), "generate-report"]),
        _ => throw new ArgumentOutOfRangeException(nameof(carrier)),
    };

    private static async Task DriveAsync(AgentTestHost host, Guid runId, Carrier carrier)
    {
        switch (carrier)
        {
            case Carrier.Every:
                await host.Harness.AdvanceAsync(TimeSpan.FromHours(30));
                return;
            case Carrier.WaitAndTimeoutPath:
                await host.DrainAsync();
                Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(false, "tighten the intro"), "review-1"));
                await host.DrainAsync();
                await host.Harness.AdvanceAsync(RevisionLoopGraph.Patience);
                Assert.Equal(AgentWaitReason.Signal, (await RunAsync(host, runId)).Wait?.Reason);
                Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(false, "still too long"), "review-3"));
                break;
            case Carrier.ProposalWithApproval:
                for (var pass = 1; pass <= 3; pass++)
                {
                    await host.DrainAsync();
                    var approval = (await RunAsync(host, runId)).Wait?.Approval;
                    Assert.NotNull(approval);
                    Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
                }
                break;
        }
        await host.DrainAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARerunInTheMiddleOfALoop_ReadsThePassItsRouteCommitted_AndTheLoopStillRunsExactlyItsCap(bool rollOver)
    {
        var host = Host(rollOver, maxAttempts: 1);
        var runId = await host.Agents.StartAsync<FlakyLoopGraph, InquiryState>(Inquiry(99));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Failed, (await RunAsync(host, runId)).Status);
        var members = new List<JobRecord>();
        foreach (var segment in await SegmentsOfAsync(host, runId))
        {
            members.AddRange((await host.Harness.Store.GetWorkflowAsync(segment))!.Members);
        }
        var failed = Assert.Single(members, m => m.State == JobState.DeadLettered);

        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(failed.JobId, "alice", "the search service timed out")).Outcome);
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.True(run.Status == AgentRunStatus.Completed, $"The run is {run.Status}: {run.FailureReason}");
        Assert.Equal(["plan", .. Passes(3, "search", "evaluate"), "report"], StateOf(run, RepeatTestJson.Default.InquiryState).Trail);
        Assert.Equal(["plan", "search", "evaluate", "search", "search", "evaluate", "search", "evaluate", "generate-report"], Nodes(run));
        Assert.NotNull(run.History[4].RerunOf);
    }

    [Fact]
    public async Task NestedLoops_CountApart_AndEachOuterPassRunsTheInnerLoopFromItsFirstPass()
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<NestedLoopGraph, InquiryState>(Inquiry(99));

        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal([.. Passes(2, "plan", "search", "search", "evaluate"), "generate-report"], Nodes(run));
    }

    [Fact]
    public async Task ALoopsEnd_CountsTheNextPassInTheCursor_AndAnInnerExitRemovesOnlyItsOwnCount()
    {
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in NestedLoopGraph.Definition.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var nodes = ((AgentDefinition<InquiryState>)NestedLoopGraph.Definition).Nodes;
        async Task<(string, RouteCursor)> AfterAsync(string node, RouteCursor cursor)
        {
            var context = new AgentContext(Guid.NewGuid(), Guid.NewGuid(), 1, node, CancellationToken.None) { Cursor = cursor, Json = RepeatTestJson.Default.Options };
            var next = Assert.IsType<NodeResult<InquiryState>.Continue>(await nodes[node](provider, Inquiry(99), context));
            return (next.Node, next.Cursor);
        }
        var stray = RouteCursor.Empty.With("stray", 7);

        Assert.Equal(("search", RouteCursor.Empty), await AfterAsync("plan", RouteCursor.Empty));
        Assert.Equal(("search", stray.With("search-loop", 2)), await AfterAsync("search", stray));
        Assert.Equal(("evaluate", stray.With("plan-loop", 2)), await AfterAsync("search", stray.With("plan-loop", 2).With("search-loop", 2)));
        Assert.Equal(("plan", stray.With("plan-loop", 2)), await AfterAsync("evaluate", stray));
        Assert.Equal(("generate-report", stray), await AfterAsync("evaluate", stray.With("plan-loop", 2)));
        Assert.Equal(("generate-report", stray), await AfterAsync("evaluate", stray.With("plan-loop", 9)));
    }

    [Fact]
    public async Task ALoopCap_EndsTheLoopAndTheRunGoesOn_ButMaxNodeExecutions_FailsTheRun()
    {
        var capped = Host(maxNodeExecutions: 8);
        var limited = Host(maxNodeExecutions: 7);
        var cappedId = await capped.Agents.StartAsync<ResearchLoopGraph, InquiryState>(Inquiry(99));
        var limitedId = await limited.Agents.StartAsync<ResearchLoopGraph, InquiryState>(Inquiry(99));

        await capped.DrainAsync();
        await limited.DrainAsync();

        var completed = await RunAsync(capped, cappedId);
        Assert.Equal((AgentRunStatus.Completed, "generate-report"), (completed.Status, completed.History[^1].Node));
        var failed = await RunAsync(limited, limitedId);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal(7, failed.History.Count);
    }

    [Fact]
    public async Task ALoopInAFragment_RunsUnderItsPrefix_AndTwoUsesOfTheFragmentCountApart()
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<FragmentLoopGraph, InquiryState>(Inquiry(99));

        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["plan", .. Passes(2, "first/search", "first/evaluate"), .. Passes(2, "second/search", "second/evaluate"), "generate-report"],
            Nodes(run));
        Assert.Equal(
            ["first/search-loop#until", "second/search-loop#until"],
            AgentGraph<InquiryState>.Create("fragment-loop").Use(InquiryFragments.DeepSearch, name: "first").Use(InquiryFragments.DeepSearch, name: "second")
                .Compile().Edges.Select(e => e.To).Where(to => to.EndsWith("#until", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheGraphModel_ShowsEachLoopsEnd_WithItsExitAndItsWayBack()
    {
        var research = AgentGraph<InquiryState>
            .Create("research-loop")
            .Then<PlanNode>()
            .Repeat(loop => loop.Then<SearchNode>().Then<EvaluateNode>().Until(s => s.IsSufficient).MaxIterations(3))
            .Then<GenerateReportNode>()
            .Compile();
        var shipment = AgentGraph<ShipmentState>
            .Create("shipment-watch")
            .Repeat(poll => poll.Then<CheckShipmentNode>().Until(s => s.Status == "delivered", label: "delivered").MaxIterations(24).Every(TimeSpan.FromHours(1)))
            .Branch(branch => branch.When(s => s.Status != "delivered", label: "not delivered").Fail(s => s.OrderId))
            .Compile();

        Assert.Empty(research.Problems);
        Assert.Equal(
        [
            new GraphEdge("plan", "search", null),
            new GraphEdge("search", "evaluate", null),
            new GraphEdge("evaluate", "search-loop#until", null),
            new GraphEdge("search-loop#until", "generate-report", "s => s.IsSufficient, or pass 3"),
            new GraphEdge("search-loop#until", "search", "again"),
            new GraphEdge("generate-report", "[complete]", null),
        ],
            research.Edges);
        Assert.Empty(shipment.Problems);
        Assert.Equal(
        [
            new GraphEdge("check-shipment", "check-shipment-loop#until", null),
            new GraphEdge("check-shipment-loop#until", "branch#1", "delivered, or pass 24"),
            new GraphEdge("branch#1", "[fail]", "not delivered"),
            new GraphEdge("branch#1", "[complete]", "otherwise"),
            new GraphEdge("check-shipment-loop#until", "check-shipment", "again, delay 1 hour"),
        ],
            shipment.Edges);
    }

    [Fact]
    public void Build_RefusesEachBadLoop_AndNamesTheFix()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<InquiryState>
            .Create("bad-loops")
            .Repeat(loop => loop.Then<PlanNode>())
            .Repeat(loop => loop.Then<SearchNode>().MaxIterations(0).Every(TimeSpan.Zero))
            .Repeat(loop => loop.Until(s => s.IsSufficient).MaxIterations(2), name: "idle")
            .Repeat(loop => loop.Branch(branch => branch.When(s => s.IsSufficient).Then<EvaluateNode>()), name: "choosy")
            .Repeat(loop => loop.Then<GenerateReportNode>().MaxIterations(2).Until(s => s.IsSufficient).Then<EvaluateNode>(name: "late").MaxIterations(3).Every(TimeSpan.FromMinutes(-1)))
            .Repeat(loop => loop.Then<SearchNode>(name: "again").MaxIterations(2), name: "plan")
            .Repeat(loop => loop.Then<SearchNode>(name: "spaced").MaxIterations(2), name: "a loop")
            .Repeat(loop => loop.Then<SearchNode>(name: "twin").MaxIterations(2), name: "twins")
            .Repeat(loop => loop.Then<SearchNode>(name: "twin-again").MaxIterations(2), name: "twins")
            .Repeat(loop => loop.Then<SearchNode>(name: "paced").Delay(TimeSpan.FromMinutes(1)).MaxIterations(2).Every(TimeSpan.FromHours(1)), name: "paced-loop")
            .Build());

        Assert.Equal(
        [
            "Repeat(..., name: \"idle\") has an empty body. Add a step to it, such as Then<TStep>().",
            "Delay(00:01:00) can be followed by the Every(01:00:00) of Repeat(..., name: \"paced-loop\"), but a delay must end at a position. " +
                "Put a position, such as a Then<TStep>(), between the Delay and what follows.",
            "Loop 'generate-report-loop' has Every(-00:01:00). The wait between passes is more than zero. To start each pass at once, remove Every.",
            "Loop 'generate-report-loop' calls MaxIterations twice. Keep one.",
            "Loop 'generate-report-loop' has Then after its Until. Put Until, MaxIterations, and Every after the body's steps, " +
                "because the loop tests its exit after the whole body.",
            "The body of Repeat(..., name: \"choosy\") starts with Branch, not a position, and a loop goes back to its first position on each pass. " +
                "Add a step before the Branch, such as Then<TStep>().",
            "Repeat(..., name: \"choosy\") has no MaxIterations(...), so a loop whose Until never holds ends only at a run limit, " +
                "which fails the run. Add one, such as .MaxIterations(10).",
            "Loop 'search-loop' has MaxIterations(0). A loop runs at least one pass, so its cap is 1 or more.",
            "Loop 'search-loop' has Every(00:00:00). The wait between passes is more than zero. To start each pass at once, remove Every.",
            "Loop 'plan-loop' has no MaxIterations(...), so a loop whose Until never holds ends only at a run limit, " +
                "which fails the run. Add one, such as .MaxIterations(10).",
            "2 loops are named 'twins': Repeat(..., name: \"twins\"), Repeat(..., name: \"twins\"). Give one another name: .Repeat(..., name: \"...\").",
            "Loop name 'a loop' of Repeat(..., name: \"a loop\") is not valid. An id is 1 to 64 characters of ASCII letters, digits, '-', and '_', " +
                "and starts with a letter. Give the loop a valid name: .Repeat(..., name: \"...\").",
            "Loop 'plan' of Repeat(..., name: \"plan\") has the id of a position. Give the loop another name: .Repeat(..., name: \"...\").",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesALoopWhoseBodyStartsWithAnUnnamedLoop_AndSaysToNameOne()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<InquiryState>
            .Create("nested-defaults")
            .Repeat(outer => outer.Repeat(inner => inner.Then<SearchNode>().MaxIterations(2)).MaxIterations(2))
            .Build());

        Assert.Equal(
        [
            "2 loops are named 'search-loop': Repeat(...), Repeat(...). A loop without a name takes the last part of its first position's id, " +
                "so two loops can share one, as a loop whose body starts with another loop does. Give one a name: .Repeat(..., name: \"...\").",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesABodyThatStartsWithoutAPosition_WithEveryOtherProblemOfItsLoop()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<InquiryState>
            .Create("bodies")
            .Then<PlanNode>()
            .Repeat(loop => loop.Branch(branch => branch.When(s => s.IsSufficient).Then<EvaluateNode>()).Every(TimeSpan.Zero), name: "a b")
            .Repeat(outer => outer.Repeat(inner => inner.MaxIterations(2)).Then<SearchNode>().MaxIterations(2))
            .Build());

        Assert.Equal(
        [
            "Repeat(...) has an empty body. Add a step to it, such as Then<TStep>().",
            "The body of Repeat(..., name: \"a b\") starts with Branch, not a position, and a loop goes back to its first position on each pass. " +
                "Add a step before the Branch, such as Then<TStep>().",
            "Repeat(..., name: \"a b\") has no MaxIterations(...), so a loop whose Until never holds ends only at a run limit, " +
                "which fails the run. Add one, such as .MaxIterations(10).",
            "Repeat(..., name: \"a b\") has Every(00:00:00). The wait between passes is more than zero. To start each pass at once, remove Every.",
            "Loop name 'a b' of Repeat(..., name: \"a b\") is not valid. An id is 1 to 64 characters of ASCII letters, digits, '-', and '_', " +
                "and starts with a letter. Give the loop a valid name: .Repeat(..., name: \"...\").",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesALoopNameThatIsOver64CharactersWithItsFragmentsPrefix()
    {
        var prefix = new string('d', PositionIds.MaxLength - "/search-loop".Length + 1);

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<InquiryState>
            .Create("long-loop")
            .Use(InquiryFragments.DeepSearch, name: prefix)
            .Build());

        Assert.Equal(
            [$"Loop name '{prefix}/search-loop' of Repeat(...) is 65 characters. A loop name with the prefixes of its fragments is at most 64 characters. " +
                "Give the loop a short name: .Repeat(..., name: \"...\"), or shorten the name of a fragment around it."],
            refused.Problems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUntilThatThrows_FailsTheRunAtOnce_WithoutARetry(bool runsRoutesTwice)
    {
        var definition = (AgentDefinition<InquiryState>)AgentGraph<InquiryState>
            .Create("throwing-until")
            .Repeat(loop => loop.Then<SearchNode>().Until(s => s.Searches > 0 ? throw new InvalidOperationException("the evaluation is missing") : false).MaxIterations(3))
            .Build();
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in definition.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var context = new AgentContext(Guid.NewGuid(), Guid.NewGuid(), 1, "search", CancellationToken.None) { Json = RepeatTestJson.Default.Options, RunsRoutesTwice = runsRoutesTwice };

        var failed = Assert.IsType<NodeResult<InquiryState>.Fail>(await definition.Nodes["search"](provider, Inquiry(99), context));

        Assert.Equal(
            "The end of loop 'search-loop' after position 'search' threw, and the run fails without a retry, because a route reads only the committed state. " +
                "InvalidOperationException: the evaluation is missing",
            failed.Reason);
    }

    [Fact]
    public void RepeatAndUntil_RefuseANullFunction()
    {
        var graph = AgentGraph<InquiryState>.Create("nulls");

        Assert.Equal("body", Assert.Throws<ArgumentNullException>(() => graph.Repeat(null!)).ParamName);
        Assert.Equal("condition", Assert.Throws<ArgumentNullException>(() => graph.Repeat(loop => loop.Until(null!))).ParamName);
    }
}
