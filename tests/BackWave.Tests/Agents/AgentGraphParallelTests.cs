using System.Text.Json;
using BackWave.Storage;
using BackWave.Pro.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphParallelTests
{
    private static readonly string[] ResearchBranches = ["search-web", "search-documents", "search-database"];

    private static FindingsState Objective(string? down = null) => new("durable agents", down, [], []);

    private static async Task<(AgentRun Run, FindingsState? State)> RunAsync<TAgent>(AgentTestHost host, FindingsState start)
        where TAgent : IAgent<FindingsState>
    {
        var runId = await host.Agents.StartAsync<TAgent, FindingsState>(start);
        await host.DrainAsync();
        return await ReadAsync(host, runId);
    }

    private static async Task<(AgentRun Run, FindingsState? State)> ReadAsync(AgentTestHost host, Guid runId)
    {
        var run = await host.Agents.GetRunAsync(runId);
        Assert.NotNull(run);
        return (run, run.Status == AgentRunStatus.Completed ? run.State.Deserialize(ParallelTestJson.Default.FindingsState) : null);
    }

    private static async Task RunToTheBranchesAsync(AgentTestHost host)
    {
        foreach (var _ in new[] { "plan", "fork" })
        {
            var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
    }

    [Fact]
    public async Task AResearchGraph_RunsEveryBranchThenTheJoin_InTheSlotsOfTheSameAgentClass()
    {
        var host = new AgentTestHost();

        var (graph, state) = await RunAsync<ResearchParallelGraph>(host, Objective());
        var (agentClass, classState) = await RunAsync<ResearchParallelClass>(host, Objective());

        Assert.Equal(AgentRunStatus.Completed, graph.Status);
        Assert.Equal(
            [("plan", null), ("search-web", "search-web"), ("search-documents", "search-documents"), ("search-database", "search-database"),
                ("merge-findings", null), ("evaluate", null), ("generate-report", null)],
            graph.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(
            [
                "search-database: completed with database on durable agents",
                "search-documents: completed with documents on durable agents",
                "search-web: completed with web on durable agents",
            ],
            state!.Findings);
        Assert.Equal(["plan", "merge", "evaluate", "report"], state.Trail);
        Assert.Equal(AgentRunStatus.Completed, agentClass.Status);
        Assert.Equal(classState!.Findings, state.Findings);
        Assert.Equal(classState.Trail, state.Trail);
        Assert.Equal((await host.SlotsAsync(agentClass.RunId)).Count, (await host.SlotsAsync(graph.RunId)).Count);
        Assert.Equal(8, (await host.SlotsAsync(graph.RunId)).Count);
    }

    [Fact]
    public async Task AParallelBlockInAFragment_RunsUnderItsPrefix_AndTheJoinReadsEachBranchByItsPrefixedId()
    {
        var host = new AgentTestHost();

        var (run, state) = await RunAsync<FragmentParallelGraph>(host, Objective());

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            [("plan", null), ("first/search-web", "first/search-web"), ("first/search-documents", "first/search-documents"),
                ("first/merge-findings", null), ("evaluate", null)],
            run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(
            ["first/search-documents: completed with documents on durable agents", "first/search-web: completed with web on durable agents"],
            state!.Findings);
    }

    [Fact]
    public async Task TheJoin_ReadsAFailedBranchAndACancelledBranch_AndTheRunGoesOn()
    {
        var host = new AgentTestHost(maxAttempts: 2, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ResearchParallelGraph, FindingsState>(Objective(down: "database"));
        await RunToTheBranchesAsync(host);
        var documents = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "search-documents").ExecutionId;

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel,
            Scope = AgentControlScope.Execution(documents),
            Actor = "alice",
            Reason = "the documents index is rebuilding",
        });
        await host.DrainAsync();

        var (run, state) = await ReadAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("search-database: failed (The branch ended DeadLettered", state!.Findings[0]);
        Assert.Contains("the database is down", state.Findings[0]);
        Assert.Equal(["search-documents: skipped", "search-web: completed with web on durable agents"], state.Findings[1..]);
        Assert.Equal(["plan", "merge", "evaluate", "report"], state.Trail);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "search-database"));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "search-documents");
        Assert.Single(host.Log.Runs, r => r.Node == "merge-findings");
    }

    [Fact]
    public async Task ABranchStepThatReturnsNull_FailsOnlyItsBranch_AndTheJoinReadsTheReason()
    {
        var host = new AgentTestHost();

        var (run, state) = await RunAsync<NullBranchGraph>(host, Objective());

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            [
                "null-search: failed (Step NullSearchNode of position 'null-search' returned null. A step returns the new state.)",
                "search-web: completed with web on durable agents",
            ],
            state!.Findings);
        Assert.Single(host.Log.Runs, r => r.Node == "null-search");
    }

    [Fact]
    public async Task AOneBranchBlock_AndTheWidestBlock_EachJoinEveryBranch()
    {
        var host = new AgentTestHost();

        var (one, oneState) = await RunAsync<OneBranchGraph>(host, Objective());
        var (widest, widestState) = await RunAsync<WidestParallelGraph>(host, Objective());

        Assert.Equal(AgentRunStatus.Completed, one.Status);
        Assert.Equal(["search-web: completed with web on durable agents"], oneState!.Findings);
        Assert.Equal(AgentRunStatus.Completed, widest.Status);
        var names = Enumerable.Range(1, NodeResult<FindingsState>.FanOut.MaxBranches).Select(i => $"web-{i:D2}").ToList();
        Assert.Equal(names.Select(n => $"{n}: completed with web on durable agents"), widestState!.Findings);
        Assert.Equal(["plan", .. names, "merge-findings"], widest.History.Select(h => h.Node));
    }

    [Fact]
    public void Build_RefusesASixteenthBranch_WithTheFix()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<FindingsState>
            .Create("too-wide")
            .Then<PlanNode>()
            .Parallel(parallel =>
            {
                for (var i = 1; i <= NodeResult<FindingsState>.FanOut.MaxBranches + 1; i++)
                {
                    parallel.Branch<SearchWebNode>(name: $"web-{i}");
                }
                parallel.Join<MergeFindingsNode>();
            })
            .Build());

        Assert.Equal(
            ["A Parallel block has 16 branches, and a block runs 1 to 15. " +
                "Do the work of several branches in one branch's step, or move the rest into a second Parallel block."],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesABlockWithNoBranches_NoJoin_ASecondJoin_AndABranchAfterTheJoin_InOneMessage()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<FindingsState>
            .Create("bad-blocks")
            .Then<PlanNode>()
            .Parallel(parallel => parallel.Join<MergeFindingsNode>())
            .Parallel(parallel => parallel.Branch<SearchWebNode>())
            .Parallel(parallel =>
            {
                parallel.Branch<SearchDocumentsNode>().Join<MergeFindingsNode>(name: "merge-documents");
                parallel.Join<NullJoinNode>();
            })
            .Parallel(parallel =>
            {
                parallel.Branch<SearchDatabaseNode>().Join<MergeFindingsNode>(name: "merge-database");
                parallel.Branch<GenerateReportNode>();
            })
            .Build());

        Assert.Equal(
        [
            "A Parallel block has no branches. Add one with Branch<TStep>() before its Join.",
            "A Parallel block has no Join. End it with Join<TJoin>(), which reads every branch's outcome.",
            "A Parallel block has 2 joins: Join<MergeFindingsNode>(\"merge-documents\"), Join<NullJoinNode>(). Keep one.",
            "A Parallel block has Branch<GenerateReportNode>() after its Join. Move it before the Join, which runs once every branch has ended.",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesTwoBranchesThatShareAnId_WithTheBranchCallThatRenamesOne()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<FindingsState>
            .Create("two-webs")
            .Parallel(parallel => parallel
                .Branch<SearchWebNode>()
                .Branch<SearchWebNode>()
                .Join<MergeFindingsNode>())
            .Build());

        Assert.Equal(
            ["2 positions have the id 'search-web': Branch<SearchWebNode>(), Branch<SearchWebNode>(). Give one a name: .Branch<SearchWebNode>(name: \"...\")."],
            refused.Problems);
    }

    [Fact]
    public async Task ALeadingParallelBlock_StartsAtARoutingPositionNamedStart_ThatRunsNoStep()
    {
        var host = new AgentTestHost();

        var (run, state) = await RunAsync<ParallelFirstGraph>(host, Objective());

        Assert.Equal("start", ParallelFirstGraph.Definition.StartNode);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["start", "search-web", "search-documents", "merge-findings", "generate-report"], run.History.Select(h => h.Node));
        Assert.Equal(["merge", "report"], state!.Trail);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "start");
    }

    [Fact]
    public void ARoutingStartPosition_NamesTheParallelBlockAfterIt()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<FindingsState>
            .Create("two-starts")
            .Parallel(parallel => parallel.Branch<SearchWebNode>().Join<MergeFindingsNode>())
            .Then<GenerateReportNode>(name: "start")
            .Build());

        Assert.Equal(
            ["2 positions have the id 'start': Then<GenerateReportNode>(\"start\"), the routing position before the first Parallel. " +
                "Give one a name: .Then<GenerateReportNode>(name: \"...\")."],
            refused.Problems);
    }

    [Fact]
    public async Task AJoinThatReturnsNull_FailsTheRunAtOnce()
    {
        var host = new AgentTestHost();

        var (run, _) = await RunAsync<NullJoinGraph>(host, Objective());

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("Join NullJoinNode of position 'null-join' returned null. A join returns the new state.", run.FailureReason);
        Assert.Single(host.Log.Runs, r => r.Node == "null-join");
    }

    [Fact]
    public async Task TheFork_GivesNoBranchACursor_AndTheJoinCarriesTheCursorOn_FromAStepAndFromTheStartPosition()
    {
        var research = (AgentDefinition<FindingsState>)ResearchParallelGraph.Definition;
        var first = (AgentDefinition<FindingsState>)ParallelFirstGraph.Definition;
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in research.Registrations.Concat(first.Registrations))
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var cursor = RouteCursor.Empty.With("outer", 2).With("inner", 1);
        AgentContext At(string node, IReadOnlyDictionary<string, BranchOutcome<FindingsState>>? joined = null) => new(Guid.NewGuid(), Guid.NewGuid(), 1, node, CancellationToken.None)
        {
            Cursor = cursor,
            Json = ParallelTestJson.Default.Options,
            JoinedBranches = joined,
        };

        var fromStep = Assert.IsType<NodeResult<FindingsState>.FanOut>(await research.Nodes["plan"](provider, Objective(), At("plan")));
        var fromStart = Assert.IsType<NodeResult<FindingsState>.FanOut>(await first.Nodes["start"](provider, Objective(), At("start")));
        var joined = Assert.IsType<NodeResult<FindingsState>.Continue>(await research.Nodes["merge-findings"](
            provider, Objective(), At("merge-findings", new Dictionary<string, BranchOutcome<FindingsState>> { ["search-web"] = new BranchOutcome<FindingsState>.Skipped() })));

        Assert.Equal(ResearchBranches, fromStep.Branches.Keys);
        Assert.All(fromStep.Branches, b => Assert.Equal((b.Key, RouteCursor.Empty), (b.Value.Node, b.Value.Cursor)));
        Assert.Equal(("merge-findings", cursor), (fromStep.Then.Node, fromStep.Then.Cursor));
        Assert.Equal(("merge-findings", cursor), (fromStart.Then.Node, fromStart.Then.Cursor));
        Assert.Equal(("evaluate", cursor), (joined.Node, joined.Cursor));
    }

    [Fact]
    public async Task AJoinTheRunReachesWithoutItsFanOut_FailsTheRun_SinceItHasNoBranchOutcomes()
    {
        var research = (AgentDefinition<FindingsState>)ResearchParallelGraph.Definition;
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in research.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();

        var result = await research.Nodes["merge-findings"](
            provider, Objective(), new AgentContext(Guid.NewGuid(), Guid.NewGuid(), 1, "merge-findings", CancellationToken.None) { Json = ParallelTestJson.Default.Options });

        Assert.Equal(
            "Position 'merge-findings' is the join of a Parallel block, and the run reached it without the block's fan-out, so it has no branch outcomes to read.",
            Assert.IsType<NodeResult<FindingsState>.Fail>(result).Reason);
    }

    [Fact]
    public async Task ABranchTheRunReachesOutsideItsFanOut_FailsTheRunBeforeItsStepRuns_SinceCompletingWouldEndTheRun()
    {
        var host = new AgentTestHost();
        var research = (AgentDefinition<FindingsState>)ResearchParallelGraph.Definition;
        AgentContext At(string? branch) => new(Guid.NewGuid(), Guid.NewGuid(), 1, "search-web", CancellationToken.None)
        {
            Json = ParallelTestJson.Default.Options,
            Branch = branch,
        };

        var outside = await research.Nodes["search-web"](host.Services, Objective(), At(branch: null));
        var inside = await research.Nodes["search-web"](host.Services, Objective(), At(branch: "search-web"));

        Assert.Equal(
            "Position 'search-web' is a branch of a Parallel block, and the run reached it outside the block's fan-out, because a deploy moved " +
                "the position into the block while the run waited at it. To move a position into a Parallel block, give the branch a new id, " +
                "and keep the old position until no run waits at it.",
            Assert.IsType<NodeResult<FindingsState>.Fail>(outside).Reason);
        Assert.Equal(["web on durable agents"], Assert.IsType<NodeResult<FindingsState>.Complete>(inside).State.Findings);
        Assert.Single(host.Log.Runs);
    }

    [Fact]
    public void TheGraphModel_LeadsEachBranchToTheJoin_FromAForkPoint()
    {
        var model = AgentGraph<FindingsState>
            .Create("research-parallel")
            .Then<PlanNode>()
            .Parallel(parallel => parallel
                .Branch<SearchWebNode>()
                .Branch<SearchDocumentsNode>()
                .Join<MergeFindingsNode>())
            .Then<GenerateReportNode>()
            .Compile();

        Assert.Empty(model.Problems);
        Assert.Equal(
        [
            new GraphEdge("plan", "parallel#1", null),
            new GraphEdge("parallel#1", "search-web", null),
            new GraphEdge("parallel#1", "search-documents", null),
            new GraphEdge("search-web", "merge-findings", null),
            new GraphEdge("search-documents", "merge-findings", null),
            new GraphEdge("merge-findings", "generate-report", null),
            new GraphEdge("generate-report", "[complete]", null),
        ],
            model.Edges);
        Assert.Equal(["plan", "search-web", "search-documents", "merge-findings", "generate-report"], model.Positions.Select(p => p.Id));
        Assert.Equal(typeof(MergeFindingsNode), model.Positions.Single(p => p.Id == "merge-findings").Step);
        Assert.False(PositionIds.IsValid("parallel#1"));
    }

    [Fact]
    public void Add_RegistersEveryBranchStepAndTheJoinAsScoped()
    {
        var services = new ServiceCollection().AddSingleton<NodeLog>();

        services.UseAgents(agents => agents.Add<ResearchParallelGraph>(o => o.Json(ParallelTestJson.Default)));

        Assert.All(
            new[] { typeof(PlanNode), typeof(SearchWebNode), typeof(SearchDocumentsNode), typeof(SearchDatabaseNode), typeof(MergeFindingsNode), typeof(EvaluateNode) },
            step => Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == step).Lifetime));
    }
}
