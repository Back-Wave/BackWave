using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentGraphDurableTests
{
    private static DraftState Draft(string title = "launch") => new(title, []);

    private static DeskState Ticket(decimal amount = 40m, string order = "order-1", string ward = "complete") => new(order, amount, [], ward);

    private static async Task<AgentRun> RunAsync(AgentTestHost host, Guid runId) => (await host.Agents.GetRunAsync(runId))!;

    private static IEnumerable<string> Nodes(AgentRun run) => run.History.Select(h => h.Node);

    private static DraftState DraftOf(AgentRun run) => run.State.Deserialize(GraphDurableTestJson.Default.DraftState)!;

    private static DeskState DeskOf(AgentRun run) => run.State.Deserialize(GraphDurableTestJson.Default.DeskState)!;

    private static FindingsState FindingsOf(AgentRun run) => run.State.Deserialize(GraphDurableTestJson.Default.FindingsState)!;

    private static FindingsState Objective() => new("x", null, [], []);

    private static async Task<IReadOnlyList<Guid>> ChildrenAsync(AgentTestHost host, Guid runId)
        => await host.Harness.Store.FindRunsAsync("$ancestor", runId.ToString("D"), null, 50);

    private static GovernanceBuilder ApprovalOver50(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-approval",
            r => r.Effect.Amount <= 50m || r.Approver is not null
                ? PolicyDecision.Allow
                : PolicyDecision.RequireApproval("a refund over 50.00 needs a person"));

    private static async Task<OrphanAttempt> RunWithOutcomeAsync(AgentTestHost host, string workerId)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync(workerId);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, workerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        return attempt;
    }

    private static async Task AssertTheRetryCommittedTheLostDecisionAsync(AgentTestHost host, OrphanAttempt lost)
    {
        Assert.Equal(2, (await host.Harness.Store.GetJobAsync(lost.Job.JobId))!.Attempt);
        Assert.Equal(lost.Output.ToArray(), (await host.Harness.Store.GetJobOutputAsync(lost.Job.JobId))!.Value.ToArray());
    }

    [Fact]
    public async Task ThePressReleaseGraph_WaitsForTheEditorsReview_FoldsItIntoTheState_AndPublishes()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<PressReleaseGraph, DraftState>(Draft());
        var started = host.Harness.Now;
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Waiting, waiting.Status);
        Assert.Equal((AgentWaitReason.Signal, "editor-review", started + PressReleaseGraph.Patience), (waiting.Wait!.Reason, waiting.Wait.WaitKey, waiting.Wait.Until));
        Assert.Equal(["write-draft", "editor-review"], Nodes(waiting));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, "ship it"), "review-1", sender: "editor"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["write-draft", "editor-review", "editor-review", "publish"], Nodes(run));
        Assert.Equal(["write", "approved", "publish"], DraftOf(run).Trail);
        Assert.Equal("ship it", DraftOf(run).Notes);
        Assert.Equal([("write-draft", 1), ("publish", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task ThePressReleaseGraph_WithNoAnswerInTwoDays_RunsEscalate_ThenGoesOnAfterTheWait()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<PressReleaseGraph, DraftState>(Draft());
        await host.DrainAsync();

        await host.Harness.AdvanceAsync(PressReleaseGraph.Patience);

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["write-draft", "editor-review", "editor-review", "escalate", "archive"], Nodes(run));
        Assert.Equal(["write", "escalate", "archive"], DraftOf(run).Trail);
    }

    [Fact]
    public async Task AWaitRightBeforeAParallelBlock_AnsweredByASignal_FansOutAfterTheFold_AndGoesOnAfterTheJoin()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ReviewedResearchGraph, FindingsState>(Objective());
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(host, runId)).Status);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1", sender: "editor"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            [("plan", null), ("editor-review", null), ("editor-review", null), ("search-web", "search-web"), ("docs", "docs"), ("merge-findings", null), ("generate-report", null)],
            run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(["plan", "approved", "merge", "report"], FindingsOf(run).Trail);
        Assert.Equal(["docs: completed with documents on x", "search-web: completed with web on x"], FindingsOf(run).Findings);
    }

    [Fact]
    public async Task ATimeoutPathThatHoldsAParallelBlock_FansOutWhenTheWaitTimesOut_AndCompletesAtItsEnd()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ReviewedResearchGraph, FindingsState>(Objective());
        await host.DrainAsync();

        await host.Harness.AdvanceAsync(ReviewedResearchGraph.Patience);
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            [("plan", null), ("editor-review", null), ("editor-review", null), ("search-database", "search-database"), ("search-documents", "search-documents"), ("late-merge", null)],
            run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(["plan", "merge"], FindingsOf(run).Trail);
        Assert.Equal(["search-database: completed with database on x", "search-documents: completed with documents on x"], FindingsOf(run).Findings);
    }

    [Fact]
    public async Task ARefundOf120_WaitsForAnApproval_AndDispatchesOnceAfterApproveAsync()
    {
        var host = new AgentTestHost(governance: g => ApprovalOver50(g));
        var runId = await host.Agents.StartAsync<RefundProposalGraph, DeskState>(Ticket(120m));
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        Assert.Equal(("payments.refund", 120m), (waiting.Wait!.Approval!.Effect, waiting.Wait.Approval.Parameters.GetProperty("amount").GetDecimal()));
        Assert.Empty(host.Ledger.Calls);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, waiting.Wait.Approval.ActionHash, "bob"));
        await host.DrainAsync();
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, waiting.Wait.Approval.ActionHash, "bob"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["take", "fold", "close"], DeskOf(run).Trail);
        Assert.Equal("refunded refund-1", DeskOf(run).Outcome);
        Assert.Single(host.Ledger.Calls);
        Assert.Equal(["take-ticket", "issue-refund", "issue-refund", "close-ticket"], Nodes(run));
        Assert.Equal(run.History[1].ExecutionId.ToString("D"), Assert.Single(host.Ledger.Refunds).Key);
    }

    [Fact]
    public async Task AWaitAndAProposalInsideAFragment_RunUnderItsPrefix_WakeThereAndFoldThere()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<ReviewedRefundGraph, DeskState>(Ticket(40m));
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "editor-review"), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.WaitKey));
        Assert.Equal(["take-ticket", "approval/editor-review"], Nodes(waiting));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1", sender: "editor"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["take-ticket", "approval/editor-review", "approval/editor-review", "approval/issue-refund", "approval/issue-refund", "close-ticket"],
            Nodes(run));
        Assert.Equal(["take", "approved", "fold", "close"], DeskOf(run).Trail);
        Assert.Equal("refunded refund-1", DeskOf(run).Outcome);
        Assert.Equal(run.History[3].ExecutionId.ToString("D"), Assert.Single(host.Ledger.Refunds).Key);
    }

    [Fact]
    public async Task AProposalRightBeforeAParallelBlock_FansOutAfterItFoldsTheOutcome_AndGoesOnAfterTheJoin()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<FundedResearchGraph, FindingsState>(Objective());
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            [("plan", null), ("issue-refund", null), ("issue-refund", null), ("search-web", "search-web"), ("search-documents", "search-documents"), ("merge-findings", null), ("generate-report", null)],
            run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(["plan", "paid", "merge", "report"], FindingsOf(run).Trail);
    }

    [Fact]
    public async Task TheRefundDeskGraph_StartsItsChild_WaitsForIt_FoldsItsEnd_AndCompletes()
    {
        var host = new AgentTestHost(governance: g => ApprovalOver50(g));
        var runId = await host.Agents.StartAsync<RefundDeskGraph, DeskState>(Ticket(120m));
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        var childId = Assert.Single(await ChildrenAsync(host, runId));
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Child, childId), (waiting.Status, waiting.Wait?.Reason, waiting.Wait?.ChildRunId));
        var child = await RunAsync(host, childId);
        Assert.Equal(("refunder", runId, AgentWaitReason.Approval), (child.Agent, child.ParentRunId, child.Wait?.Reason));

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(childId, child.Wait!.Approval!.ActionHash, "bob"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, childId)).Status);
        Assert.Equal(["take-ticket", "refund-agent", "refund-agent", "close-ticket"], Nodes(run));
        Assert.Equal(["take", "fold", "close"], DeskOf(run).Trail);
        Assert.Equal("child completed: succeeded refund-1", DeskOf(run).Outcome);
        Assert.Single(host.Ledger.Refunds);
    }

    [Fact]
    public async Task ADeniedEffect_IsFoldedIntoTheState_AndTheGraphGoesOn()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<RefundProposalGraph, DeskState>(Ticket(500m));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied: ", DeskOf(run).Outcome);
        Assert.Contains("a refund of 500 is over 100", DeskOf(run).Outcome);
        Assert.Equal(["take", "fold", "close"], DeskOf(run).Trail);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task AnEffectWhoseOutcomeIsUnknown_IsFoldedIntoTheState_AndTheGraphGoesOn()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundProposalGraph, DeskState>(Ticket(40m));
        await RunWithOutcomeAsync(host, "take-worker");
        await RunWithOutcomeAsync(host, "propose-worker");
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Revoke, Scope = AgentControlScope.Capability("payments.refund"), Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("unknown: ", DeskOf(run).Outcome);
        Assert.Equal(["take", "fold", "close"], DeskOf(run).Trail);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task AChildThatFails_IsFoldedIntoTheState_AndNeverFailsTheParent()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<WardDeskGraph, DeskState>(Ticket(ward: "fail"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("failed: the ward gave up", DeskOf(run).Outcome);
        Assert.Equal(["close"], DeskOf(run).Trail);
        Assert.Equal(AgentRunStatus.Failed, (await RunAsync(host, Assert.Single(await ChildrenAsync(host, runId)))).Status);
    }

    [Fact]
    public async Task AChildThatIsCancelled_IsFoldedIntoTheState_AndTheParentGoesOn()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WardDeskGraph, DeskState>(Ticket(ward: "wait"));
        await host.DrainAsync();
        var ward = Assert.Single(await ChildrenAsync(host, runId));
        Assert.Equal(AgentWaitReason.Child, (await RunAsync(host, runId)).Wait?.Reason);

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(ward), Actor = "alice", Reason = "the ward hung",
        });
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, ward)).Status);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("cancelled: ", DeskOf(run).Outcome);
        Assert.Equal(["close"], DeskOf(run).Trail);
    }

    [Fact]
    public async Task ACrashAfterAWaitsFold_BeforeItsSlotCommits_CommitsOneDecision()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<PressReleaseGraph, DraftState>(Draft());
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1");

        var lost = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["write-draft", "editor-review", "editor-review", "publish"], Nodes(run));
        Assert.Equal(["write", "approved", "publish"], DraftOf(run).Trail);
        await AssertTheRetryCommittedTheLostDecisionAsync(host, lost);
        Assert.Equal([("write-draft", 1), ("publish", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task ACrashAfterAProposalsFold_BeforeItsSlotCommits_CommitsOneDecision_AndDispatchesOnce()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<RefundProposalGraph, DeskState>(Ticket(40m));
        await RunWithOutcomeAsync(host, "take-worker");
        await RunWithOutcomeAsync(host, "propose-worker");
        await RunWithOutcomeAsync(host, "govern-worker");

        var lost = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["take", "fold", "close"], DeskOf(run).Trail);
        Assert.Equal("refunded refund-1", DeskOf(run).Outcome);
        await AssertTheRetryCommittedTheLostDecisionAsync(host, lost);
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task ADelay_WaitsBeforeTheNextPosition_AndAddsNoPosition()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<FollowUpGraph, DeskState>(Ticket());
        var started = host.Harness.Now;
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Delay, started + FollowUpGraph.Wait), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.Until));
        Assert.Equal(["take-ticket"], Nodes(waiting));
        await host.Harness.AdvanceAsync(FollowUpGraph.Wait);

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["take-ticket", "close-ticket"], Nodes(run));
        Assert.Equal(["take", "close"], DeskOf(run).Trail);
        Assert.Equal(["take-ticket", "close-ticket"], ((AgentDefinition<DeskState>)FollowUpGraph.Definition).Nodes.Keys);
    }

    [Theory]
    [InlineData(40, 1, new[] { "start", "take-ticket", "close-ticket" })]
    [InlineData(500, 2, new[] { "start", "take-ticket", "recheck", "close-ticket" })]
    public async Task ALeadingDelay_StartsAtTheRoutingPositionNamedStart_AndADelayInAnArm_WaitsInThatArm(decimal amount, int days, string[] positions)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SnoozeGraph, DeskState>(Ticket(amount));

        await host.DrainAsync();
        Assert.Equal(["start"], Nodes(await RunAsync(host, runId)));
        await host.Harness.AdvanceAsync(SnoozeGraph.Wait * days);

        var run = await RunAsync(host, runId);
        Assert.Equal("start", SnoozeGraph.Definition.StartNode);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(positions, Nodes(run));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "start");
    }

    [Fact]
    public async Task ATimeoutPath_EndsTheRunWithFailOrComplete_AndNothingAfterTheWaitRuns()
    {
        var host = new AgentTestHost();
        var failing = await host.Agents.StartAsync<DeadlineGraph, DraftState>(Draft("embargoed"));
        var completing = await host.Agents.StartAsync<DeadlineGraph, DraftState>(Draft("open"));
        var answered = await host.Agents.StartAsync<DeadlineGraph, DraftState>(Draft("open"));
        await host.DrainAsync();
        await host.Agents.SignalAsync(answered, new EditorReview(true, null), "review-1");

        await host.Harness.AdvanceAsync(DeadlineGraph.Patience);

        var failed = await RunAsync(host, failing);
        Assert.Equal((AgentRunStatus.Failed, "no editor answered for 'embargoed' in time"), (failed.Status, failed.FailureReason));
        var completed = await RunAsync(host, completing);
        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(["write-draft", "open-review", "open-review", "archive"], Nodes(completed));
        Assert.Equal(["write", "archive"], DraftOf(completed).Trail);
        Assert.Equal(["write-draft", "open-review", "open-review", "publish"], Nodes(await RunAsync(host, answered)));
    }

    [Fact]
    public async Task AWaitWithNoTimeoutPath_GoesOnAfterTheWait_WithTheStateUnchanged_WhenItsTimeoutPasses()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<PatientGraph, DraftState>(Draft());
        await host.DrainAsync();

        await host.Harness.AdvanceAsync(PatientGraph.Patience);

        var run = await RunAsync(host, runId);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["start", "editor-review", "editor-review", "publish"], Nodes(run));
        Assert.Equal(["publish"], DraftOf(run).Trail);
    }

    [Fact]
    public async Task AWaitWithNoTimeout_WaitsUntilItsSignalComes()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<PatientGraph, DraftState>(Draft("forever"));
        await host.DrainAsync();

        await host.Harness.AdvanceAsync(TimeSpan.FromDays(365));

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "editor-review", (DateTimeOffset?)null), (waiting.Status, waiting.Wait!.Reason, waiting.Wait.WaitKey, waiting.Wait.Until));
        Assert.Equal(["start", "forever"], Nodes(waiting));
    }

    [Theory]
    [InlineData("throw", "The fold of position 'editor-review' threw, and the run fails without a retry, because a fold reads only committed values. InvalidOperationException: the fold read a missing note")]
    [InlineData("null", "The fold of position 'editor-review' returned null. A fold returns the new state.")]
    public async Task AFoldThatThrowsOrReturnsNull_FailsTheRunAtOnce_WithoutARetry(string title, string reason)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<BadFoldGraph, DraftState>(Draft(title));
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new EditorReview(true, null), "review-1");
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Failed, reason), (run.Status, run.FailureReason));
        Assert.All(await host.SlotsAsync(runId), slot => Assert.Equal(1, slot.Attempt));
        Assert.Empty(host.Log.Runs);
    }

    [Fact]
    public async Task AnEffectThatThrowsAsItIsBuilt_FailsTheRunAtOnce_AndProposesNothing()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<BadFactoryGraph, DeskState>(Ticket(order: "throw"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal(
            (AgentRunStatus.Failed, "The effect of position 'issue-refund' threw, and the run fails without a retry, because a route reads only the committed state. " +
                "InvalidOperationException: the amount is not a number"),
            (run.Status, run.FailureReason));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision }));
        Assert.Empty(host.Ledger.Calls);
    }

    [Theory]
    [InlineData(40, "The child start of position 'refund-agent' threw, and the run fails without a retry, because a route reads only the committed state. " +
        "InvalidOperationException: the ticket has no order")]
    [InlineData(-1, "The child start of position 'refund-agent' returned null. A child start returns the child's initial state.")]
    public async Task AChildStartThatThrowsOrReturnsNull_FailsTheRunAtOnce_AndStartsNoChild(decimal amount, string reason)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<BadFactoryGraph, DeskState>(Ticket(amount, order: "orphan"));
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Failed, reason), (run.Status, run.FailureReason));
        Assert.All(await host.SlotsAsync(runId), slot => Assert.Equal(1, slot.Attempt));
        Assert.Empty(await ChildrenAsync(host, runId));
    }

    [Fact]
    public async Task EveryThenThatAConstructBuilds_CarriesTheCursorOfTheSlotThatRunsIt()
    {
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        foreach (var register in FollowUpGraph.Definition.Registrations)
        {
            register(services);
        }
        using var provider = services.BuildServiceProvider();
        var cursor = RouteCursor.Empty.With("outer", 2).With("inner", 1);
        AgentContext At(string node) => new(Guid.NewGuid(), Guid.NewGuid(), 1, node, CancellationToken.None)
        {
            Cursor = cursor,
            Json = GraphDurableTestJson.Default.Options,
        };
        async Task<NodeResult<TState>> RunNodeAsync<TState>(AgentDefinition definition, string node, TState state, AgentContext context)
            => await ((AgentDefinition<TState>)definition).Nodes[node](provider, state, context);
        var review = JsonSerializer.SerializeToUtf8Bytes(new EditorReview(true, null), GraphDurableTestJson.Default.EditorReview);
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new RefundReceipt("refund-9", "order-1", 40m), GraphDurableTestJson.Default.RefundReceipt);
        var signalled = At("editor-review");
        signalled.Wake = new AgentWake.Signal("editor-review", review);
        var timedOut = At("editor-review");
        timedOut.Wake = new AgentWake.TimedOut();
        var decided = At("issue-refund");
        decided.Effected = new EffectResult(EffectVerdict.Succeeded, null, receipt);
        var ended = At("refund-agent");
        ended.ChildEnded = new ChildEnd(Guid.NewGuid(), ChildEndKind.Failed, "gave up", default, null, typeof(RefundState).FullName);

        var delay = Assert.IsType<NodeResult<DeskState>.Delay>(await RunNodeAsync(FollowUpGraph.Definition, "take-ticket", Ticket(), At("take-ticket")));
        var folded = Assert.IsType<NodeResult<DraftState>.Continue>(await RunNodeAsync(PressReleaseGraph.Definition, "editor-review", Draft(), signalled));
        var late = Assert.IsType<NodeResult<DraftState>.Continue>(await RunNodeAsync(PressReleaseGraph.Definition, "editor-review", Draft(), timedOut));
        var proposed = Assert.IsType<NodeResult<DeskState>.Effect>(await RunNodeAsync(RefundProposalGraph.Definition, "issue-refund", Ticket(), At("issue-refund")));
        var outcome = Assert.IsType<NodeResult<DeskState>.Continue>(await RunNodeAsync(RefundProposalGraph.Definition, "issue-refund", Ticket(), decided));
        var started = Assert.IsType<NodeResult<DeskState>.StartChild>(await RunNodeAsync(RefundDeskGraph.Definition, "refund-agent", Ticket(), At("refund-agent")));
        var childEnd = Assert.IsType<NodeResult<DeskState>.Continue>(await RunNodeAsync(RefundDeskGraph.Definition, "refund-agent", Ticket(), ended));

        Assert.Equal<(string, RouteCursor)>(
            [("close-ticket", cursor), ("publish", cursor), ("escalate", cursor), ("issue-refund", cursor), ("close-ticket", cursor), ("refund-agent", cursor), ("close-ticket", cursor)],
            [
                (delay.Then.Node, delay.Then.Cursor), (folded.Node, folded.Cursor), (late.Node, late.Cursor), (proposed.Then.Node, proposed.Then.Cursor),
                (outcome.Node, outcome.Cursor), (started.Then.Node, started.Then.Cursor), (childEnd.Node, childEnd.Cursor),
            ]);
    }

    [Fact]
    public void Build_RefusesADelayThatCanBeFollowedByAnythingButAPosition_AndANegativeDelay()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DeskState>
            .Create("bad-delays")
            .Delay(TimeSpan.FromMinutes(-1))
            .Then<TakeTicketNode>()
            .Delay(TimeSpan.FromMinutes(5))
            .Delay(TimeSpan.FromMinutes(10))
            .Branch(branch => branch
                .When(s => s.Amount == 0m)
                    .Complete())
            .Then<CloseTicketNode>()
            .Delay(TimeSpan.FromMinutes(15))
            .Branch(branch => branch
                .When(s => s.Amount > 100m)
                    .Then<TakeTicketNode>(name: "recheck")
                .Otherwise()
                    .Fail(_ => "small"))
            .Then<CloseTicketNode>(name: "close-again")
            .Delay(TimeSpan.FromHours(1))
            .Build());

        Assert.Equal(
        [
            "Delay(-00:01:00) waits a negative time. A delay is zero or more.",
            "Delay(01:00:00) can be followed by the end of the run, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
            "Delay(00:15:00) can be followed by a Fail(...) that ends the run, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
            "Delay(00:10:00) can be followed by the end of the run, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
            "Delay(00:05:00) can be followed by another Delay, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesADelayRightBeforeAParallelBlock_WhichFansOutInsteadOfTakingAPosition()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<FindingsState>
            .Create("delayed-fan-out")
            .Delay(TimeSpan.FromMinutes(1))
            .Parallel(block => block
                .Branch<SearchWebNode>()
                .Join<MergeFindingsNode>())
            .Then<EvaluateNode>()
            .Delay(TimeSpan.FromMinutes(2))
            .Parallel(block => block
                .Branch<SearchDocumentsNode>()
                .Join<MergeFindingsNode>(name: "merge-again"))
            .Then<GenerateReportNode>()
            .Build());

        Assert.Equal(
        [
            "Delay(00:02:00) can be followed by a Parallel block, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
            "Delay(00:01:00) can be followed by a Parallel block, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_RefusesANegativeTimeout_ATimeoutPathWithNoTimeoutOrNoStep_AStepAfterItsEnd_AndAReservedSignal()
    {
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DraftState>
            .Create("bad-waits")
            .WaitFor<EditorReview>(TimeSpan.FromMinutes(-5), (s, review) => s.Apply(review))
            .WaitFor<EditorReview>(null, (s, review) => s.Apply(review), late => late.Then<EscalateNode>(), name: "no-deadline")
            .WaitFor<EditorReview>(TimeSpan.FromHours(1), (s, review) => s.Apply(review), late => { }, name: "empty-path")
            .WaitFor<EditorReview>(
                TimeSpan.FromHours(1),
                (s, review) => s.Apply(review),
                late =>
                {
                    late.Complete();
                    late.Then<EscalateNode>(name: "escalate-late");
                },
                name: "overrun")
            .WaitFor<ChildEndLookalike>(null, (s, _) => s)
            .Build());

        Assert.Equal(
        [
            "WaitFor<EditorReview>() has the timeout -00:05:00. A timeout is zero or more, or null to wait until the signal comes.",
            "WaitFor<EditorReview>(\"no-deadline\") has a timeout path but no timeout, so the path never runs. Give it a timeout, or remove onTimeout.",
            "The timeout path of WaitFor<EditorReview>(\"empty-path\") is empty. Add a step to it, or end it with Complete() or Fail(...).",
            "The timeout path of WaitFor<EditorReview>(\"overrun\") has a step or a second end after its Complete() or Fail(...). " +
                "Nothing after the end of a timeout path runs.",
            "WaitFor<ChildEndLookalike>() cannot wait for its signal. Signal ChildEndLookalike is named 'child:lookalike', and a name that starts with " +
                "'child:' is reserved for BackWave Agents' own signals. Give the signal another name in its [AgentSignal(...)].",
        ],
            refused.Problems);
    }

    [Fact]
    public void Build_NamesTheFixOfTheConstructThatMadeADuplicateOrAnInvalidId()
    {
        var desk = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DeskState>
            .Create("two-refunds")
            .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), (s, _) => s)
            .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), (s, _) => s)
            .Child<RefundAgent, RefundState>(s => new RefundState(s.Order, s.Amount), (s, _) => s, name: "refund/child")
            .Build());
        var drafts = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DraftState>
            .Create("two-reviews")
            .WaitFor<EditorReview>(null, (s, review) => s.Apply(review))
            .WaitFor<EditorReview>(null, (s, review) => s.Apply(review))
            .Build());

        Assert.Equal(
        [
            "2 positions have the id 'issue-refund': Propose<IssueRefund, RefundReceipt>(), Propose<IssueRefund, RefundReceipt>(). " +
                "Give one a name: .Propose<IssueRefund, RefundReceipt>(..., name: \"...\").",
            "Position id 'refund/child' of Child<RefundAgent, RefundState>(\"refund/child\") is not valid. An id is 1 to 64 characters of ASCII " +
                "letters, digits, '-', and '_', and starts with a letter. Give it a name: .Child<RefundAgent, RefundState>(..., name: \"...\").",
        ],
            desk.Problems);
        Assert.Equal(
            ["2 positions have the id 'editor-review': WaitFor<EditorReview>(), WaitFor<EditorReview>(). Give one a name: .WaitFor<EditorReview>(..., name: \"...\")."],
            drafts.Problems);
    }

    [Fact]
    public void Build_RefusesAWaitWhoseIdWithItsFragmentsPrefixIsOver64Characters_WithTheFix()
    {
        // 51 + "/editor-review" is 65 characters, and 51 + "/issue-refund" is 64, the longest id there is.
        var prefix = new string('r', 51);

        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DeskState>
            .Create("long-review")
            .Use(DeskFragments.ReviewedRefund, name: prefix)
            .Build());

        Assert.Equal(
            [$"Position id '{prefix}/editor-review' of WaitFor<EditorReview>() is 65 characters. An id with the prefixes of its fragments and " +
                "includes is at most 64 characters. Give it a shorter name with .WaitFor<EditorReview>(..., name: \"...\"), " +
                "or shorten the name of a fragment or include around it."],
            refused.Problems);
    }

    [Fact]
    public void AChildInsideAFragment_TakesItsPrefix_AndAnOverLongPrefixedChildIdIsRefusedWithItsRename()
    {
        // 52 + "/refund-agent" is 65 characters.
        var prefix = new string('k', 52);

        var definition = AgentGraph<DeskState>
            .Create("child-in-fragment")
            .Then<TakeTicketNode>()
            .Use(DeskFragments.ChildRefund, name: "outer")
            .Build();
        var refused = Assert.Throws<InvalidAgentGraphException>(() => AgentGraph<DeskState>
            .Create("long-child")
            .Use(DeskFragments.ChildRefund, name: prefix)
            .Build());

        Assert.Equal([("outer/refund-agent", typeof(RefundAgent))], definition.Children);
        Assert.Contains("outer/refund-agent", definition.Nodes.Keys);
        Assert.Equal(
            [$"Position id '{prefix}/refund-agent' of Child<RefundAgent, RefundState>() is 65 characters. An id with the prefixes of its fragments and " +
                "includes is at most 64 characters. Give it a shorter name with .Child<RefundAgent, RefundState>(..., name: \"...\"), " +
                "or shorten the name of a fragment or include around it."],
            refused.Problems);
    }

    [Fact]
    public void TheDurableConstructs_RefuseANullFunction()
    {
        var drafts = AgentGraph<DraftState>.Create("nulls");
        var desks = AgentGraph<DeskState>.Create("nulls");

        Assert.Equal("onSignal", Assert.Throws<ArgumentNullException>(() => drafts.WaitFor<EditorReview>(null, null!)).ParamName);
        Assert.Equal("effect", Assert.Throws<ArgumentNullException>(() => desks.Propose<IssueRefund, RefundReceipt>(null!, (s, _) => s)).ParamName);
        Assert.Equal("onOutcome", Assert.Throws<ArgumentNullException>(() => desks.Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Order, s.Amount), null!)).ParamName);
        Assert.Equal("start", Assert.Throws<ArgumentNullException>(() => desks.Child<RefundAgent, RefundState>(null!, (s, _) => s)).ParamName);
        Assert.Equal("onEnd", Assert.Throws<ArgumentNullException>(() => desks.Child<RefundAgent, RefundState>(s => new RefundState(s.Order, s.Amount), null!)).ParamName);
        Assert.Equal("reason", Assert.Throws<ArgumentNullException>(
            () => drafts.WaitFor<EditorReview>(TimeSpan.FromHours(1), (s, review) => s.Apply(review), late => late.Fail(null!))).ParamName);
    }

    [Fact]
    public void TheGraphModel_ShowsTheSignalAndTimeoutExitsOfAWait_AndTheOutcomeExitsOfAProposalAndAChild()
    {
        var model = AgentGraph<DraftState>
            .Create("every-wait")
            .Then<WriteDraftNode>()
            .Delay(TimeSpan.FromMinutes(5))
            .WaitFor<EditorReview>(TimeSpan.FromDays(2), (s, review) => s.Apply(review), late => late.Then<EscalateNode>())
            .Propose<IssueRefund, RefundReceipt>(s => new IssueRefund(s.Title, 1m), (s, _) => s)
            .Child<RefundAgent, RefundState>(s => new RefundState(s.Title, 1m), (s, _) => s)
            .Then<PublishNode>()
            .Compile();

        Assert.Empty(model.Problems);
        Assert.Equal(
        [
            new GraphEdge("write-draft", "editor-review", "delay 00:05:00"),
            new GraphEdge("editor-review", "issue-refund", "editor-review"),
            new GraphEdge("editor-review", "escalate", "timeout 2.00:00:00"),
            new GraphEdge("issue-refund", "refund-agent", "outcome"),
            new GraphEdge("escalate", "issue-refund", null),
            new GraphEdge("refund-agent", "publish", "outcome"),
            new GraphEdge("publish", "[complete]", null),
        ],
            model.Edges);
        Assert.Equal(
            [("write-draft", true, null), ("editor-review", false, null), ("issue-refund", false, null), ("escalate", true, null),
                ("refund-agent", false, typeof(RefundAgent)), ("publish", true, null)],
            model.Positions.Select(p => (p.Id, p.Step is not null, p.ChildAgent)));
    }

    [Fact]
    public void UseAgents_RefusesAGraphWhoseChildAgentItDoesNotAdd_AndTakesItOnceItIsAdded()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(agents => agents
            .Add<RefundDeskGraph>(o => o.Json(GraphDurableTestJson.Default))));

        Assert.Equal(
            "Agent 'refund-desk' starts a child run of RefundAgent at position 'refund-agent', but RefundAgent is not registered. " +
                "Add it in the same UseAgents call: a.Add<RefundAgent>(...).",
            refused.Message);
        new ServiceCollection().UseAgents(agents => agents
            .Add<RefundDeskGraph>(o => o.Json(GraphDurableTestJson.Default))
            .Add<RefundAgent>(o => o.Json(AgentTestJson.Default)));
    }

    [Fact]
    public void ADelayAProposalAndAChildStart_CommitTheBytesTheirRouteRead()
    {
        var desk = (RegisteredAgent<DeskState>)RefundDeskGraph.Definition.Bind(GraphDurableTestJson.Default);
        var catalog = new AgentCatalog("deploy-1", "default", [(typeof(RefundAgent), RefundAgent.Definition.Bind(AgentTestJson.Default))], TimeSpan.FromDays(1));
        var read = JsonSerializer.SerializeToUtf8Bytes(Ticket(), GraphDurableTestJson.Default.DeskState);
        NodeResult<DeskState>.Continue Then() => new("close-ticket", new Committed<DeskState>(Ticket(amount: 999m), read));

        var delayed = Assert.IsType<NodeStep.Delay>(desk.Lower(new NodeResult<DeskState>.Delay(TimeSpan.FromHours(1), Then()), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
        var proposed = Assert.IsType<NodeStep.Effect>(desk.Lower(
            NodeResult<DeskState>.Effect.Propose(new IssueRefund("order-1", 40m), Then()), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
        var started = Assert.IsType<NodeStep.StartChild>(desk.Lower(
            NodeResult<DeskState>.StartChild.Of<RefundAgent, RefundState>(new RefundState("order-1", 40m), Then()), DateTimeOffset.UnixEpoch, RouteCursor.Empty, catalog));

        Assert.All(new[] { delayed.State, proposed.State, started.State }, state => Assert.Same(read, state));
    }
}
