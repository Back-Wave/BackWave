using System.Text.Json;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BackWave.Tests.Agents;

/// <summary>
/// The tests share <see cref="RouteCalls"/>, so they live in one class, which runs them one at a time.
/// </summary>
public sealed class AgentGraphRunsRoutesTwiceTests
{
    private const string Fix = "It must read only what it is given. Move a read of anything else, such as a static field, a clock, " +
        "or a random number, into a step that writes the value into the state.";

    private static SupportState Ticket(string text) => new(text, Severity.Low, []);

    private static DeskState Desk() => new("order-1", 40m, []);

    private static async Task<AgentRun> RunAsync<TAgent, TState>(AgentTestHost host, TState start)
        where TAgent : IAgent<TState>
    {
        var runId = await host.Agents.StartAsync<TAgent, TState>(start);
        await host.DrainAsync();
        return (await host.Agents.GetRunAsync(runId))!;
    }

    [Fact]
    public async Task UnderTheHarness_ARouteThatReadsAStaticCounter_FailsTheRunAtOnce_WithBothAnswers()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingRouteGraph, SupportState>(host, Ticket("password"));

        const string evaluated = """{"Ticket":"password","Severity":0,"Trail":["analyze"]}""";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The route after 'evaluate' gave two different answers: continue to 'page-on-call' with {evaluated} and " +
                $"continue to 'draft-response' with {evaluated}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Equal(2, RouteCalls.Count);
        Assert.Equal([("evaluate", 1)], host.Log.Runs);
        Assert.All(await host.SlotsAsync(run.RunId), slot => Assert.Equal(1, slot.Attempt));
    }

    [Fact]
    public async Task UnderTheHarness_ARouteThatGivesOneAnswerForOneState_RunsTwice_AndTheRunGoesOn()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<TallyingRouteGraph, SupportState>(host, Ticket("db outage"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["analyze-ticket", "page-on-call", "finalize"], run.History.Select(h => h.Node));
        Assert.Equal(2, RouteCalls.Count);
    }

    [Fact]
    public async Task UnderTheHarness_ARouteThatChangesItsStateInPlace_GivesOneAnswer_AndTheChangeIsNotCommitted()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<InPlaceRouteGraph, SupportState>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["analyze", "page", "finalize"], run.State.Deserialize(GraphTestJson.Default.SupportState)!.Trail);
    }

    [Fact]
    public async Task UnderTheHarness_AStartRouteThatChangesItsStateInPlace_CommitsTheChange_AsAWorkerDoes()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<InPlaceStartGraph, SupportState>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["checked", "page", "finalize"], run.State.Deserialize(GraphTestJson.Default.SupportState)!.Trail);
    }

    [Fact]
    public async Task UnderTheHarness_AnExcerptOfALongReason_CutsBetweenTwoCharacters_NeverInsideOne()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingReasonGraph, SupportState>(host, Ticket("password"));

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.StartsWith("The route after 'evaluate' gave two different answers: ...\U0001F600", run.FailureReason);
        Assert.Contains("\U0001F600!1\U0001F600", run.FailureReason);
        Assert.Contains("\U0001F600!2\U0001F600", run.FailureReason);
        Assert.Contains("\U0001F600... and ...\U0001F600", run.FailureReason);
        Assert.DoesNotContain("\uFFFD", run.FailureReason);
    }

    [Fact]
    public async Task OnAWorkerHost_TheSameGraph_RunsItsRouteOnce_AndCompletes()
    {
        RouteCalls.Reset();
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton<NodeLog>()
                .AddBackWave(backwave => backwave
                    .UseStore(new InMemoryJobStore())
                    .AddWorkerGroup(new WorkerGroupOptions
                    {
                        Name = "agents",
                        Policy = new DispatchPolicy.Strict(["default"]),
                        PollInterval = TimeSpan.FromMilliseconds(25),
                    }))
                .UseAgents(agents => agents.Add<CountingRouteGraph>(o => o.Json(GraphTestJson.Default))))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await host.StartAsync(timeout.Token);
        AgentRun run;
        try
        {
            var agents = host.Services.GetRequiredService<IAgentClient>();
            var runId = await agents.StartAsync<CountingRouteGraph, SupportState>(Ticket("password"), cancellationToken: timeout.Token);
            run = await agents.WaitAsync(runId, TimeSpan.FromMilliseconds(25), timeout.Token);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["evaluate", "page-on-call", "finalize"], run.History.Select(h => h.Node));
        Assert.Equal(1, RouteCalls.Count);
    }

    [Fact]
    public async Task UnderTheHarness_TheRouteOfTheStartPosition_RunsTwice_AndTwoAnswersFailTheRun()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingStartGraph, SupportState>(host, Ticket("password"));

        const string start = """{"Ticket":"password","Severity":0,"Trail":[]}""";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The route after 'start' gave two different answers: continue to 'page-on-call' with {start} and " +
                $"continue to 'draft-response' with {start}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Empty(host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_AFoldThatReadsAStaticCounter_FailsTheRunAtOnce_WithBothStates()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<CountingFoldGraph, DraftState>(new DraftState("launch", []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed, "The fold of 'editor-review' gave two different answers: " +
                """{"Title":"launch","Trail":["write","review 1"],"Approved":false,"Notes":null} and """ +
                $$"""{"Title":"launch","Trail":["write","review 2"],"Approved":false,"Notes":null}. {{Fix}}"""),
            (run.Status, run.FailureReason));
        Assert.Equal([("write-draft", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_AFoldThatGrowsAStaticListAndReturnsIt_FailsTheRunAtOnce_WithBothStates()
    {
        SharedMarks.Items.Clear();
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SharedListFoldGraph, DraftState>(new DraftState("launch", []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed, "The fold of 'editor-review' gave two different answers: " +
                """{"Title":"launch","Trail":["review"],"Approved":false,"Notes":null} and """ +
                $$"""{"Title":"launch","Trail":["review","review"],"Approved":false,"Notes":null}. {{Fix}}"""),
            (run.Status, run.FailureReason));
    }

    [Fact]
    public async Task UnderTheHarness_AFoldThatChangesAChildsEndInPlace_CommitsWhatAWorkerCommits()
    {
        var host = new AgentTestHost();

        var run = await RunAsync<InPlaceChildEndGraph, DeskState>(host, Desk());

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["analyze", "seen", "close"], run.State.Deserialize(GraphDurableTestJson.Default.DeskState)!.Trail);
    }

    [Fact]
    public async Task UnderTheHarness_AFoldWhoseAnswersFitInTheReason_ShowsBothWhole_ThoughTheyDifferFarIn()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();
        var title = new string('t', 600);
        var runId = await host.Agents.StartAsync<CountingFoldGraph, DraftState>(new DraftState(title, []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed, "The fold of 'editor-review' gave two different answers: " +
                $$"""{"Title":"{{title}}","Trail":["write","review 1"],"Approved":false,"Notes":null} and """ +
                $$"""{"Title":"{{title}}","Trail":["write","review 2"],"Approved":false,"Notes":null}. {{Fix}}"""),
            (run.Status, run.FailureReason));
    }

    [Fact]
    public async Task UnderTheHarness_AFoldOverALargeState_ShowsWhereTheTwoAnswersDiffer_InAReasonThatFitsTheRun()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<CountingFoldGraph, DraftState>(new DraftState(new string('t', 40_000), []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.StartsWith("The fold of 'editor-review' gave two different answers: ...ttt", run.FailureReason);
        Assert.Contains("""ttt","Trail":["write","review 1"],"Approved":false,"Notes":null} and ...ttt""", run.FailureReason);
        Assert.EndsWith($$"""ttt","Trail":["write","review 2"],"Approved":false,"Notes":null}. {{Fix}}""", run.FailureReason);
        Assert.InRange(run.FailureReason!.Length, 0, 2_500);
    }

    [Fact]
    public async Task UnderTheHarness_AFoldThatChangesItsStateAndSignalInPlace_GivesOneAnswer_BecauseEachRunReadsItsOwnCopies()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<InPlaceFoldGraph, DraftState>(new DraftState("launch", []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Markup(["typo"]), "markup-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["write", "typo", "seen", "publish"], run.State.Deserialize(GraphTwiceTestJson.Default.DraftState)!.Trail);
    }

    [Fact]
    public async Task UnderTheHarness_AnEffectBuiltFromAStaticCounter_FailsTheRunAtOnce_AndProposesNothing()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingEffectGraph, DeskState>(host, Desk());

        const string taken = """{"Order":"order-1","Amount":40,"Trail":["take"],"Ward":"complete","Outcome":null}""";
        Assert.Equal(
            (AgentRunStatus.Failed, "The effect of 'issue-refund' gave two different answers: " +
                $$"""propose payments.refund {"orderId":"order-1","amount":1}, then continue to 'issue-refund' with {{taken}} and """ +
                $$"""propose payments.refund {"orderId":"order-1","amount":2}, then continue to 'issue-refund' with {{taken}}. {{Fix}}"""),
            (run.Status, run.FailureReason));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = run.RunId, Kind = GovernanceRecordKind.EffectDecision }));
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task UnderTheHarness_AChildStartBuiltFromAStaticCounter_FailsTheRunAtOnce_AndStartsNoChild()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingChildGraph, DeskState>(host, Desk());

        const string taken = """{"Order":"order-1","Amount":40,"Trail":["take"],"Ward":"complete","Outcome":null}""";
        Assert.Equal(
            (AgentRunStatus.Failed, "The child start of 'refund-agent' gave two different answers: " +
                $$"""start RefundAgent with {"Order":"order-1","Amount":1,"Kind":"typed","Raw":null,"EffectName":null,"Outcome":null,"Rounds":1}, """ +
                $$"""then continue to 'refund-agent' with {{taken}} and """ +
                $$"""start RefundAgent with {"Order":"order-1","Amount":2,"Kind":"typed","Raw":null,"EffectName":null,"Outcome":null,"Rounds":1}, """ +
                $$"""then continue to 'refund-agent' with {{taken}}. {{Fix}}"""),
            (run.Status, run.FailureReason));
        Assert.Empty(await host.Harness.Store.FindRunsAsync("$ancestor", run.RunId.ToString("D"), null, 50));
    }

    [Fact]
    public async Task UnderTheHarness_AChildStartThatGrowsAStaticListAndPassesItOn_FailsTheRunAtOnce_AndStartsNoChild()
    {
        SharedMarks.Items.Clear();
        var host = new AgentTestHost();

        var run = await RunAsync<SharedListChildGraph, DeskState>(host, Desk());

        const string taken = """{"Order":"order-1","Amount":40,"Trail":["take"],"Ward":"complete","Outcome":null}""";
        Assert.Equal(
            (AgentRunStatus.Failed, "The child start of 'plain-child-graph' gave two different answers: " +
                $$"""start PlainChildGraph with {"Ticket":"order-1","Severity":0,"Trail":["start"]}, """ +
                $$"""then continue to 'plain-child-graph' with {{taken}} and """ +
                $$"""start PlainChildGraph with {"Ticket":"order-1","Severity":0,"Trail":["start","start"]}, """ +
                $$"""then continue to 'plain-child-graph' with {{taken}}. {{Fix}}"""),
            (run.Status, run.FailureReason));
        Assert.Empty(await host.Harness.Store.FindRunsAsync("$ancestor", run.RunId.ToString("D"), null, 50));
    }

    [Fact]
    public void WithTheFlagOff_ARouteAFoldAndTheStartRoute_SerializeNoMoreThanAWorkerAlwaysDid_AndWithItOn_ReadOneMoreCopy()
    {
        var counting = new CountingScoreConverter();
        var json = new GraphTwiceTestJson(new JsonSerializerOptions { Converters = { counting } }).Options;
        AgentContext Context(bool twice) => new(Guid.NewGuid(), Guid.NewGuid(), 1, "score", CancellationToken.None) { Json = json, RunsRoutesTwice = twice };
        var point = new GraphPoint(AgentPointKind.Choice, "", [1], null);
        point.Number(1);
        var route = new GraphRoute<Score>.Choice(
            point, [new(s => s.Points > 1, "high", new GraphRoute<Score>.To("high"))], new GraphRoute<Score>.To("low"));
        (int Writes, int Reads) Count(Func<NodeResult<Score>> run)
        {
            counting.Reset();
            Assert.Equal("high", Assert.IsType<NodeResult<Score>.Continue>(run()).Node);
            return (counting.Writes, counting.Reads);
        }

        Assert.Equal((1, 1), Count(() => GraphRoutes.After("score", route, new Score(2), Context(twice: false))));
        Assert.Equal((1, 1), Count(() => GraphRoutes.Fold("score", (s, bonus) => s with { Points = s.Points + bonus }, new Score(1), 1, () => 1, route, Context(twice: false))));
        Assert.Equal((0, 0), Count(() => GraphRoutes.Route("start", route, new Committed<Score>(new Score(2), null), Context(twice: false))));
        Assert.Equal((1, 2), Count(() => GraphRoutes.After("score", route, new Score(2), Context(twice: true))));
    }

    [Fact]
    public async Task UnderTheHarness_ARouteInsideAFragmentThatReadsAStaticCounter_FailsTheRun_NamingThePrefixedPosition()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<FragmentCountingRouteGraph, SupportState>(host, Ticket("password"));

        const string evaluated = """{"Ticket":"password","Severity":0,"Trail":["analyze"]}""";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The route after 'triage/evaluate' gave two different answers: continue to 'triage/page-on-call' with {evaluated} and " +
                $"continue to 'triage/draft-response' with {evaluated}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Equal(2, RouteCalls.Count);
        Assert.Equal([("triage/evaluate", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_AFoldInsideAFragmentThatReadsAStaticCounter_FailsTheRun_NamingThePrefixedPosition()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<FragmentCountingFoldGraph, DraftState>(new DraftState("launch", []));
        await host.DrainAsync();

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Failed, "The fold of 'review/editor-review' gave two different answers: " +
                """{"Title":"launch","Trail":["write","review 1"],"Approved":false,"Notes":null} and """ +
                $$"""{"Title":"launch","Trail":["write","review 2"],"Approved":false,"Notes":null}. {{Fix}}"""),
            (run.Status, run.FailureReason));
        Assert.Equal([("write-draft", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_ARouteRightBeforeAParallelBlockThatReadsAStaticCounter_FailsTheRun_AndFansOutToNoBranch()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingBeforeParallelGraph, FindingsState>(host, new FindingsState("pricing", null, [], []));

        const string planned = """{"Objective":"pricing","Down":null,"Findings":[],"Trail":["plan"]}""";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The route after 'plan' gave two different answers: complete with {planned} and " +
                $"fan out to search-web (continue to 'search-web' with {planned}), search-documents (continue to 'search-documents' with {planned}), " +
                $"then continue to 'merge-findings' with {planned}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Equal(2, RouteCalls.Count);
        Assert.Equal([("plan", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_TheRouteAfterAParallelBlocksJoinThatReadsAStaticCounter_FailsTheRun_NamingTheJoin()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingAfterParallelGraph, FindingsState>(host, new FindingsState("pricing", null, [], []));

        const string merged = "{\"Objective\":\"pricing\",\"Down\":null,\"Findings\":[\"search-documents: completed with documents on pricing\"," +
            "\"search-web: completed with web on pricing\"],\"Trail\":[\"plan\",\"merge\"]}";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The route after 'merge-findings' gave two different answers: continue to 'evaluate' with {merged} and " +
                $"continue to 'generate-report' with {merged}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Equal(2, RouteCalls.Count);
        Assert.Equal(["plan", "search-web", "search-documents", "merge-findings"], host.Log.Runs.Select(r => r.Node));
    }

    [Fact]
    public async Task UnderTheHarness_ALoopsUntilThatReadsAStaticCounter_FailsTheRunAtOnce_NamingTheLoopAndItsPosition()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<CountingUntilGraph, Repeating.InquiryState>(host, new Repeating.InquiryState(99, []));

        const string searched = """{"SufficientAfter":99,"Trail":["search"],"Searches":1,"IsSufficient":false}""";
        Assert.Equal(
            (AgentRunStatus.Failed, $"The end of loop 'search-loop' after 'search' gave two different answers: continue to 'generate-report' with {searched} and " +
                $"continue to 'search' at passes search-loop=2 with {searched}. {Fix}"),
            (run.Status, run.FailureReason));
        Assert.Equal(2, RouteCalls.Count);
        Assert.Equal([("search", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task UnderTheHarness_ALoopsUntilThatGivesOneAnswerForOneState_RunsTwiceAtEachPassEnd_AndTheLoopExitsByIt()
    {
        RouteCalls.Reset();
        var host = new AgentTestHost();

        var run = await RunAsync<TallyingUntilGraph, Repeating.InquiryState>(host, new Repeating.InquiryState(2, []));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["search", "evaluate", "search", "evaluate", "generate-report"], run.History.Select(h => h.Node));
        Assert.Equal(4, RouteCalls.Count);
    }
}
