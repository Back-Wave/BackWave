using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentSegmentTests
{
    private const string Cents = "cents";

    private static Action<Type, AgentOptions> Segments<TAgent>(int nodes, Action<AgentOptions>? more = null)
        => (type, options) =>
        {
            if (type == typeof(TAgent))
            {
                options.Limits(l => l.NodesPerSegment = nodes);
                more?.Invoke(options);
            }
        };

    private static Action<Type, AgentOptions> Segments(int nodes) => (_, options) => options.Limits(l => l.NodesPerSegment = nodes);

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static async Task<IReadOnlyList<Guid>> SegmentsOfAsync(AgentTestHost host, Guid runId)
        => await ((IRunIndexStore)host.Harness.Store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 100);

    /// <summary>Purges the run's first segment alone: its members finished first, so they are the oldest terminal jobs.</summary>
    private static async Task PurgeFirstSegmentAsync(AgentTestHost host, Guid runId)
    {
        var members = (await host.Harness.Store.GetWorkflowAsync(runId))!.Members.Count;
        Assert.Equal(members, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), members));
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(runId));
    }

    /// <summary>Purges every segment of every run whose members all ended, and leaves each run's live segment.</summary>
    private static async Task PurgeEndedSegmentsAsync(AgentTestHost host)
        => Assert.True(await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 1_000) > 0);

    /// <summary>Claims the run's one due slot, runs it, and reports its outcome, as a worker does.</summary>
    private static async Task RunDueSlotAsync(AgentTestHost host)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync("worker");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
    }

    /// <summary>
    /// An operator whose every budget set first lets the run's due roll-over slot run, so the run continues in a new
    /// segment between the operator's read of the run's current segment and its set.
    /// </summary>
    private static AgentOperator RacingOperator(AgentTestHost host)
    {
        var racing = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundSetBudget = async set =>
            {
                await RunDueSlotAsync(host);
                return await set();
            },
        };
        return new BackWaveOperator(racing, host.Harness.Client.Clock).Agents(host.Services);
    }

    private static void AllowBudgets(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeBudget = (_, _) => ValueTask.FromResult(true);
    }

    private static AgentBudgetRequest Budget(Guid runId, long limit)
        => new() { Scope = AgentBudgetScope.Run(runId), Unit = Cents, Mode = BudgetMode.Hard, Limit = limit, Actor = "alice" };

    [Fact]
    public async Task ARunOf2500Nodes_SpansThreeSegments_WithOneLiveSegmentAtEveryNode()
    {
        var host = new AgentTestHost();
        var violations = new List<string>();
        host.Probe.OnNode = async (run, count) =>
        {
            if (count % 100 is 0 or 1)
            {
                var live = 0;
                foreach (var segment in await SegmentsOfAsync(host, run))
                {
                    live += (await host.Harness.Store.GetWorkflowAsync(segment))!.Members.Any(m => !m.State.IsTerminal()) ? 1 : 0;
                }
                if (live != 1)
                {
                    violations.Add($"node {count}: {live} live segments");
                }
            }
        };
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2_500));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(2_500, run.Totals.NodeExecutions);
        Assert.Equal(2_500, run.State.Deserialize(SegmentTestJson.Default.CountState)!.Count);
        Assert.Equal(3, run.Segments.Count);
        Assert.Equal(run.Segments.ToHashSet(), (await SegmentsOfAsync(host, runId)).ToHashSet());
        Assert.Equal(runId, run.Segments[0]);
        Assert.Equal(Enumerable.Range(1, 2_500).Select(_ => "Count"), run.History.Select(h => h.Node));
        Assert.Empty(violations);
    }

    [Fact]
    public async Task AKillBeforeTheContinueCommits_RetriesCleanly()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("root-worker");
        await host.Harness.Store.ReportOutcomeAsync(root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output);
        var crashing = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { AroundContinue = _ => throw new SimulatedCrash() };

        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker", store: crashing));

        Assert.Equal([runId], await SegmentsOfAsync(host, runId));
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(RunSegments.Next(runId)));
        await host.DrainAsync();
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 3, 3), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
    }

    [Fact]
    public async Task AKillAfterTheContinueCommits_GetsDuplicateWorkflowOnTheRetry_AndCommitsTheSameOutput()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("root-worker");
        await host.Harness.Store.ReportOutcomeAsync(root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output);
        var results = new List<WorkflowEnqueueResult>();
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundContinue = async continue_ =>
            {
                var result = await continue_();
                results.Add(result);
                return result;
            },
        };

        var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromSeconds(1);
        var killed = await host.RunAttemptWithoutOutcomeAsync(
            "killed-worker", new ManualClock { Now = lapsed + TimeSpan.FromHours(1) }, store: counting);
        Assert.IsType<SlotOutput.RolledOver>(JsonSerializer.Deserialize(killed.Output.Span, AgentJson.Default.SlotOutput));
        Assert.NotNull(await host.Harness.Store.GetWorkflowAsync(RunSegments.Next(runId)));
        await host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition());
        var retryAt = (await host.Harness.Store.GetJobAsync(killed.Job.JobId))!.DueTime;
        var retry = await host.RunAttemptWithoutOutcomeAsync("retry-worker", new ManualClock { Now = retryAt }, store: counting, claimAt: retryAt);

        Assert.Equal([WorkflowEnqueueResult.Ok, WorkflowEnqueueResult.DuplicateWorkflow], results);
        Assert.Equal(killed.Job.JobId, retry.Job.JobId);
        Assert.Equal(killed.Output.ToArray(), retry.Output.ToArray());
        await host.Harness.Store.ReportOutcomeAsync(retry.Job.JobId, retry.WorkerId, retry.Job.Attempt, new JobOutcome.Success(), retryAt, output: retry.Output);
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 3, 3), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
    }

    [Fact]
    public async Task ACancelThatMarksTheOldSegmentFirst_RefusesTheRollOver()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("root-worker");
        await host.Harness.Store.ReportOutcomeAsync(root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output);

        var refused = await host.RunAttemptWithoutOutcomeAsync(
            "roll-over-worker", afterClaim: _ => host.Harness.Store.MarkWorkflowCancelledAsync(runId, host.Harness.Now).AsTask());

        Assert.Equal(
            new SlotOutput.Ended(RunEnd.Cancelled, ["The run was cancelled."]).End,
            Assert.IsType<SlotOutput.Ended>(JsonSerializer.Deserialize(refused.Output.Span, AgentJson.Default.SlotOutput)).End);
        Assert.Equal([runId], await SegmentsOfAsync(host, runId));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ACancelAfterTheRollOver_ReachesTheNewSegmentThroughTheSweep()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(1));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, 2), (waiting.Status, waiting.Segments.Count));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        var current = (await host.Harness.Store.GetWorkflowAsync(waiting.Segments[^1]))!;
        Assert.All(current.Members, m => Assert.True(m.State.IsTerminal()));
    }

    [Fact]
    public async Task AfterTheFirstSegmentIsPurged_GetRunStillReturnsTheRun_ItsNodeCount_AndItsSpend()
    {
        var host = new AgentTestHost(
            governance: g =>
            {
                AgentTestHost.DefaultGovernance(g);
                g.Spend<IssueRefund, RefundReceipt>(Cents, e => (long)(e.Amount * 100), r => (long)(r.Amount * 100));
            },
            agentOptions: Segments<RefundAgent>(2, o => o.Budget(Cents, BudgetMode.Hard, 100_000)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m, Rounds: 3));
        await host.DrainAsync();
        var before = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 6, 12_000L), (before.Status, before.Totals.NodeExecutions, before.Totals.Spend[Cents]));
        Assert.Equal(3, before.Segments.Count);

        await PurgeFirstSegmentAsync(host, runId);

        var after = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 6, 12_000L), (after.Status, after.Totals.NodeExecutions, after.Totals.Spend[Cents]));
        Assert.Equal(before.Segments.Skip(1), after.Segments);
        Assert.Equal(before.State.GetRawText(), after.State.GetRawText());
        var budget = Assert.Single(await ((IBudgetStore)host.Harness.Store).GetBudgetsAsync([BudgetRules.RunKey(runId, Cents)]));
        Assert.Equal((after.Segments[^1], 100_000L), (budget.WorkflowId!.Value, budget.Limit!.Value));
    }

    [Fact]
    public async Task UnconsumedSignalsMoveInOrder_AndADedupeKeyRepeatedAcrossSegments_IsAlreadyPresent()
    {
        var host = new AgentTestHost(agentOptions: Segments<CollectorAgent>(1));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 3));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "second"));

        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, 4), (waiting.Status, waiting.Segments.Count));
        Assert.Equal(AgentSignalResult.AlreadyPresent, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "carol"), "third"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice", "bob", "carol"], run.State.Deserialize(AgentTestJson.Default.CollectState)!.Answers);
    }

    [Fact]
    public async Task ASignalRetriedAfterTheSegmentThatTookItIsPurged_IsAlreadyPresent_AndIsNotTakenTwice()
    {
        var host = new AgentTestHost(agentOptions: Segments<CollectorAgent>(1));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        await host.DrainAsync();
        Assert.Equal(["alice"], host.Log.Notes);
        var segments = (await host.Agents.GetRunAsync(runId))!.Segments;

        await PurgeEndedSegmentsAsync(host);
        Assert.Equal([segments[^1]], (await host.Agents.GetRunAsync(runId))!.Segments);

        Assert.Equal(AgentSignalResult.AlreadyPresent, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "second"));
        await host.DrainAsync();
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice", "bob"], run.State.Deserialize(AgentTestJson.Default.CollectState)!.Answers);
    }

    [Fact]
    public async Task ABudgetChangeThatRacesTheRollOver_ChangesTheRunsBudget_OnItsNewSegment()
    {
        var host = new AgentTestHost(gates: AllowBudgets, agentOptions: Segments<CounterAgent>(1, o => o.Budget(Cents, BudgetMode.Hard, 1_000)));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await RunDueSlotAsync(host);

        Assert.Equal(AgentBudgetSetResult.Changed, await RacingOperator(host).SetBudgetAsync(Budget(runId, 2_000)));

        var segment = RunSegments.Next(runId);
        Assert.NotNull(await host.Harness.Store.GetWorkflowAsync(segment));
        var budget = Assert.Single(await ((IBudgetStore)host.Harness.Store).GetBudgetsAsync([BudgetRules.RunKey(runId, Cents)]));
        Assert.Equal((segment, 2_000L), (budget.WorkflowId!.Value, budget.Limit!.Value));
    }

    [Fact]
    public async Task ABudgetCreatedThatRacesTheRollOver_OutlivesThePurgeOfTheOldSegment()
    {
        var host = new AgentTestHost(gates: AllowBudgets, agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await RunDueSlotAsync(host);

        Assert.Equal(AgentBudgetSetResult.Created, await RacingOperator(host).SetBudgetAsync(Budget(runId, 2_000)));
        await PurgeFirstSegmentAsync(host, runId);

        var budget = Assert.Single(await ((IBudgetStore)host.Harness.Store).GetBudgetsAsync([BudgetRules.RunKey(runId, Cents)]));
        Assert.Equal((RunSegments.Next(runId), 2_000L), (budget.WorkflowId!.Value, budget.Limit!.Value));
    }

    [Fact]
    public async Task TheDrainStatusOfAnAttributeScope_CountsARunOnce_WhileItHandsOverToItsNewSegment()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CounterAgent>(1));
        await host.Agents.StartAsync<CounterAgent, CountState>(
            new CountState(1, 3), new AgentStartOptions { Attributes = ScopeAttributes.Empty.With("tenant", "acme") });
        await RunDueSlotAsync(host);
        var rollOver = await host.RunAttemptWithoutOutcomeAsync("roll-over-worker");
        Assert.IsType<SlotOutput.RolledOver>(JsonSerializer.Deserialize(rollOver.Output.Span, AgentJson.Default.SlotOutput));

        Assert.Equal(new AgentDrainStatus(1), await host.Operator.DrainStatusAsync(AgentControlScope.Attribute("tenant", "acme")));
    }

    [Fact]
    public async Task AWorkflowCancelOfALaterSegment_IsRefused_AndTheRunCompletes()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await RunDueSlotAsync(host);
        await RunDueSlotAsync(host);
        var later = RunSegments.Next(runId);
        Assert.NotNull(await host.Harness.Store.GetWorkflowAsync(later));

        var result = await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowAsync(later, "mallory");

        Assert.Equal((0, 0), (result.CancelledImmediately, result.CancellationRequested));
        Assert.Contains($"AgentControlScope.Run({runId:D})", result.Refusal);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ACancelMarkAfterTheContinueCommits_LeavesTheRollOverRetryRolledOver()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await RunDueSlotAsync(host);
        var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromSeconds(1);
        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker", new ManualClock { Now = lapsed + TimeSpan.FromHours(1) });
        Assert.NotNull(await host.Harness.Store.GetWorkflowAsync(RunSegments.Next(runId)));
        Assert.True(await host.Harness.Store.MarkWorkflowCancelledAsync(runId, host.Harness.Now));
        await host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition());
        var retryAt = (await host.Harness.Store.GetJobAsync(killed.Job.JobId))!.DueTime;

        var retry = await host.RunAttemptWithoutOutcomeAsync("retry-worker", new ManualClock { Now = retryAt }, claimAt: retryAt);

        Assert.Equal(killed.Job.JobId, retry.Job.JobId);
        Assert.Equal(killed.Output.ToArray(), retry.Output.ToArray());
    }

    [Fact]
    public async Task ARunThatRollsOverAgain_PastARollOverSlotKilledAfterItsContinue_ReadsItsCurrentState()
    {
        var host = new AgentTestHost(agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 4));
        await RunDueSlotAsync(host);
        await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        await RunDueSlotAsync(host);
        await RunDueSlotAsync(host);

        var run = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal((AgentRunStatus.Running, 2, 3), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        Assert.Equal(new CountState(3, 4), run.State.Deserialize(SegmentTestJson.Default.CountState));
        await host.DrainAsync();
        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 4), (run.Status, run.Totals.NodeExecutions));
    }

    [Fact]
    public async Task ACancelLiftedAfterItMarkedOnlyTheSegmentTheRunLeft_LeavesTheRunGoingOn_AndItReadsItsOwnEnd()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
        await RunDueSlotAsync(host);
        var rollOver = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        var @operator = new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock);
        Assert.Equal(ControlCancelResult.Cancelled, await @operator.MarkWhileActiveThenCancelAsync(cancel.ControlId, runId, "alice", CancellationToken.None));
        await host.Operator.LiftControlAsync(cancel.ControlId, "bob");

        await host.DrainAsync();

        Assert.Equal(JobState.Cancelled, (await host.Harness.Store.GetJobAsync(rollOver.Job.JobId))!.State);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 2, 2), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
    }

    /// <summary>
    /// A cancel's sweep reads the run's one segment, the run rolls over with no crash, and the sweep then marks the
    /// segment the run left. The mark is per segment, so once the cancel is lifted the run goes on in its new segment
    /// and completes.
    /// </summary>
    [Fact]
    public async Task ACancelSweepThatMarksTheSegmentARollOverLeftAfterItReadTheSegments_ThenTheLift_LetsTheRunComplete()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CounterAgent>(1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
        var root = await host.RunAttemptWithoutOutcomeAsync("root-worker");
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        var marks = new List<ControlCancelResult>();
        var rollingOver = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundMark = async mark =>
            {
                if (marks.Count == 0)
                {
                    Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
                        root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output));
                    await RunDueSlotAsync(host);
                }
                var marked = await mark();
                marks.Add(marked);
                return marked;
            },
        };

        var sweep = await host.RunAttemptWithoutOutcomeAsync("sweeper", store: rollingOver);
        Assert.Equal("agent-control-sweep", sweep.Job.WireName);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            sweep.Job.JobId, sweep.WorkerId, sweep.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: sweep.Output));
        Assert.Equal([ControlCancelResult.Cancelled], marks);
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 2, 2), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        Assert.All(await host.SlotsAsync(runId), slot => Assert.Equal(JobState.Succeeded, slot.State));
    }

    [Fact]
    public async Task AWaitHeldAfterAKilledAttemptClaimedItsSignalAndAppendedTheRollOver_HandsTheSignalToTheNodeAfterTheLift()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(2));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        await RunDueSlotAsync(host);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (held.Status, held.Wait?.Reason));

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "second"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice", "bob"], run.State.Deserialize(AgentTestJson.Default.CollectState)!.Answers);
    }

    [Fact]
    public async Task AFanOut_KeepsItsBranchesAndItsJoinInOneSegment_AndRollsOverOnlyAfterTheJoin()
    {
        var host = new AgentTestHost(agentOptions: Segments<SurveyAgent>(1));
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("plan", []));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(3, run.Segments.Count);
        var fanOut = (await host.Harness.Store.GetWorkflowAsync(run.Segments[1]))!;
        var branches = run.History.Where(h => h.Branch is not null).Select(h => h.ExecutionId).ToList();
        Assert.Equal(3, branches.Count);
        Assert.Subset(fanOut.Members.Select(m => m.JobId).ToHashSet(), branches.ToHashSet());
        Assert.Contains(fanOut.Members, m => m.JobId == run.History.Single(h => h.Node == "Merge").ExecutionId);
        Assert.Equal(["Report"], (await host.Agents.GetRunAsync(runId))!.History
            .Where(h => fanOut.Members.All(m => m.JobId != h.ExecutionId) && h.Node != "Plan").Select(h => h.Node));
    }

    [Fact]
    public async Task AFanOutThatRunsPastTheThreshold_RollsOverOnce_AndEachLaterSegmentRunsItsShareOfNodes()
    {
        var host = new AgentTestHost(agentOptions: Segments<FanCounterAgent>(3));
        var runId = await host.Agents.StartAsync<FanCounterAgent, CountState>(new CountState(1, 7));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, 12), (run.Status, run.Totals.NodeExecutions));
        var perSegment = new List<int>();
        foreach (var segment in run.Segments)
        {
            var members = (await host.SlotsAsync(segment)).Select(m => m.JobId).ToHashSet();
            perSegment.Add(run.History.Count(h => members.Contains(h.ExecutionId)));
        }
        Assert.Equal([6, 3, 3], perSegment);
    }

    [Fact]
    public async Task AnApprovalAskedInALaterSegment_IsAnswered_AfterTheFirstSegmentIsPurged()
    {
        var host = new AgentTestHost(
            governance: g => g
                .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                .Policy<IssueRefund>(
                    "refund-limit",
                    r => r.Effect.Amount <= 100m || r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("over 100")),
            agentOptions: Segments<RefundAgent>(1));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval, 2), (waiting.Status, waiting.Wait?.Reason, waiting.Segments.Count));

        await PurgeFirstSegmentAsync(host, runId);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, waiting.Wait!.Approval!.ActionHash, "bob"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("succeeded", run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome);
    }

    [Fact]
    public async Task ARepeatOfAnAnswerTakenInAPurgedSegment_IsTooLate_AndItsKeyStillBlocksASecondSignal()
    {
        var host = new AgentTestHost(
            governance: g => g
                .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                .Policy<IssueRefund>(
                    "refund-limit",
                    r => r.Effect.Amount <= 100m || r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("over 100")),
            agentOptions: Segments<RefundAgent>(1));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m, Rounds: 2));
        await host.DrainAsync();
        var first = (await host.Agents.GetRunAsync(runId))!.Wait!.Approval!;
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.NotEqual(first.ActionHash, waiting.Wait!.Approval!.ActionHash);
        var inbox = (ISignalInboxStore)host.Harness.Store;
        var taken = Assert.Single(await inbox.ListRunSignalsAsync(runId, $"approval:{first.ActionHash}"));

        await PurgeEndedSegmentsAsync(host);

        Assert.Null(await host.Harness.Store.GetWorkflowAsync(taken.WorkflowId));
        Assert.Empty(await inbox.ListRunSignalsAsync(runId, taken.WaitKey));
        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.ApproveAsync(runId, first.ActionHash, "bob"));
        Assert.Equal(AgentApprovalResult.TooLate, await host.Agents.RejectAsync(runId, first.ActionHash, "bob", "no"));
        var current = (await host.Agents.GetRunAsync(runId))!.Segments[^1];
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(
            new SignalPost
            {
                RunId = runId,
                WorkflowId = current,
                SignalId = Guid.NewGuid(),
                WaitKey = taken.WaitKey,
                DedupeKey = taken.DedupeKey,
                Payload = taken.Payload,
                Sender = taken.Sender,
                ExpiresAt = taken.ExpiresAt,
            },
            host.Harness.Now));
        Assert.Empty(await inbox.ListRunSignalsAsync(runId, taken.WaitKey));
    }

    [Fact]
    public async Task AChildRunThatRollsOver_TakesItsSignal_AndReportsItsEnd_ToTheParentsCurrentSegment()
    {
        var host = new AgentTestHost(agentOptions: Segments(1));
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentWaitReason.Child, 2), (waiting.Wait?.Reason, waiting.Segments.Count));
        var child = waiting.Wait!.ChildRunId!.Value;
        Assert.Equal(3, (await host.Agents.GetRunAsync(child))!.Segments.Count);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(child, new Approve(true, "bob"), "ok"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("completed approved", run.State.Deserialize(ChildTestJson.Default.GuardianState)!.Outcome);
    }

    [Fact]
    public async Task AnExecutionCancelOnTheParentsStartSlot_CancelsEverySegmentOfAChildRunThatRolledOver()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments(1));
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        var child = waiting.Wait!.ChildRunId!.Value;
        var childSegments = (await host.Agents.GetRunAsync(child))!.Segments;
        Assert.Equal(3, childSegments.Count);
        var start = (await host.SlotsAsync(waiting.Segments[^1])).Single(m => ChildReports.ChildRunId(m.JobId) == child).JobId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(start)));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(child))!.Status);
        foreach (var segment in childSegments)
        {
            Assert.All((await host.Harness.Store.GetWorkflowAsync(segment))!.Members, m => Assert.True(m.State.IsTerminal()));
        }
    }

    [Fact]
    public async Task AnExecutionCancelOnTheParentsStartSlot_CancelsAChildRunWhoseFirstSegmentWasPurged()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments(1));
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        var child = waiting.Wait!.ChildRunId!.Value;
        var start = (await host.SlotsAsync(waiting.Segments[^1])).Single(m => ChildReports.ChildRunId(m.JobId) == child).JobId;
        await PurgeEndedSegmentsAsync(host);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(child));
        var kept = (await host.Agents.GetRunAsync(child))!.Segments;
        Assert.NotEmpty(kept);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(start)));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(child))!.Status);
        foreach (var segment in kept)
        {
            Assert.All((await host.Harness.Store.GetWorkflowAsync(segment))!.Members, m => Assert.True(m.State.IsTerminal()));
        }
    }

    [Fact]
    public async Task AStartSlotRetriedAfterItsChildsFirstSegmentIsPurged_DoesNotStartTheChildAgain()
    {
        var host = new AgentTestHost(agentOptions: Segments(1));
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await RunDueSlotAsync(host);
        await RunDueSlotAsync(host);
        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        var child = ChildReports.ChildRunId(killed.Job.JobId);
        await host.Harness.RunDueAsync();
        var childSegments = (await host.Agents.GetRunAsync(child))!.Segments;
        Assert.Equal(3, childSegments.Count);
        await PurgeEndedSegmentsAsync(host);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(child));

        await host.DrainAsync();

        Assert.True((await host.Harness.Store.GetJobAsync(killed.Job.JobId))!.Attempt > 1);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(child));
        Assert.Equal(childSegments[^1], (await host.Agents.GetRunAsync(child))!.Segments[^1]);
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ADisable_HoldsARunInALaterSegment_AndALiftResumesIt()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<TickerAgent>(1));
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        Assert.Equal(2, (await host.Agents.GetRunAsync(runId))!.Segments.Count);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);
        Assert.Equal(["tick 0"], host.Log.Notes);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["tick 0", "tick 1", "tick 2"], host.Log.Notes);
        Assert.Equal(3, run.Segments.Count);
    }

    [Fact]
    public async Task ATransactionalStart_LeavesOneRunStartedRecord_AcrossItsSegments_AndARolledBackOneLeavesNone()
    {
        var host = new AgentTestHost(
            gates: g =>
            {
                AgentTestHost.AllowEverything(g);
                g.AuthorizeViewGovernance = (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything);
            },
            agentOptions: Segments<CounterAgent>(1));
        Guid committed, rolledBack;
        using (var transaction = host.Harness.BeginTransaction())
        {
            committed = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3), transaction: transaction);
            transaction.Commit();
        }
        using (var transaction = host.Harness.BeginTransaction())
        {
            rolledBack = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3), transaction: transaction);
            transaction.Rollback();
        }

        await host.DrainAsync();

        Assert.Equal(3, (await host.Agents.GetRunAsync(committed))!.Segments.Count);
        Assert.Single(await host.Operator.ListGovernanceRecordsAsync(new() { RunId = committed, Kind = GovernanceRecordKind.RunStarted }));
        Assert.Empty(await host.Operator.ListGovernanceRecordsAsync(new() { RunId = rolledBack, Kind = GovernanceRecordKind.RunStarted }));
        Assert.Null(await host.Agents.GetRunAsync(rolledBack));
    }

    /// <summary>
    /// Starts a counter run that rolls over after every node, and fails the first attempt of the new segment's root,
    /// so the root waits to retry. Returns the run and that root.
    /// </summary>
    private static async Task<(Guid RunId, JobRecord Root)> StartWithAFailedSegmentRootAsync(AgentTestHost host)
    {
        var failed = false;
        host.Probe.OnNode = (_, count) => count == 2 && !failed && (failed = true) ? throw new InvalidOperationException("flaky") : Task.CompletedTask;
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await host.Harness.RunDueAsync();
        var root = Assert.Single(await host.SlotsAsync(RunSegments.Next(runId)));
        Assert.Equal((JobState.Scheduled, 1), (root.State, root.Attempt));
        return (runId, root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARerunOfASegmentsRoot_RunsItsNodeAgain_FromTheOutputTheSegmentContinuesFrom(bool purgeTheSegmentBefore)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CounterAgent>(1));
        var (runId, root) = await StartWithAFailedSegmentRootAsync(host);
        if (purgeTheSegmentBefore)
        {
            await PurgeFirstSegmentAsync(host, runId);
        }

        var rerun = await host.Operator.RerunAsync(root.JobId, "alice", "flaky");
        Assert.Equal(AgentRerunOutcome.Requested, rerun.Outcome);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(3, run.State.Deserialize(SegmentTestJson.Default.CountState)!.Count);
        Assert.Contains(run.History, h => h.ExecutionId == rerun.RerunId && h.RerunOf == root.JobId);
    }

    [Fact]
    public async Task ARerunOfTheRun_AfterARollOver_RerunsTheInFlightNodeOfItsCurrentSegment()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CounterAgent>(1));
        var (runId, root) = await StartWithAFailedSegmentRootAsync(host);

        var rerun = Assert.Single(await host.Operator.RerunRunAsync(runId, "alice", "flaky"));

        Assert.Equal((root.JobId, AgentRerunOutcome.Requested), (rerun.ExecutionId, rerun.Outcome));
    }

    [Fact]
    public async Task ARerunOfANodeInAClosedSegment_IsRefused_AndRecordsNothing()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(1));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, 2), (waiting.Status, waiting.Segments.Count));
        var closed = waiting.History[0].ExecutionId;
        Assert.Contains(await host.SlotsAsync(runId), m => m.JobId == closed);

        var rerun = await host.Operator.RerunAsync(closed, "alice", "redo");

        Assert.Equal((AgentRerunOutcome.SegmentClosed, (Guid?)null), (rerun.Outcome, rerun.RerunId));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.RerunRequested }));
        Assert.Null(await host.Harness.Store.GetJobAsync(LineageIds.Rerun(closed)));
    }

    /// <summary>
    /// Starts a collector run that rolls over after its first node and waits for a signal in its second segment, then
    /// runs the first of two purge passes over the first segment: it deletes the node and leaves the roll-over slot.
    /// Returns the run, the roll-over slot, and the slot that waits.
    /// </summary>
    private static async Task<(Guid RunId, Guid RollOver, Guid Waiting)> StartAndHalfPurgeTheFirstSegmentAsync(AgentTestHost host)
    {
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();
        var waiting = (await host.SlotsAsync(RunSegments.Next(runId))).Single(m => !m.State.IsTerminal()).JobId;

        Assert.Equal(1, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 1));

        var rollOver = Assert.Single(await host.SlotsAsync(runId));
        Assert.True(JsonSerializer.Deserialize(rollOver.Payload.Span, AgentJson.Default.AgentSlot)!.RollOver);
        return (runId, rollOver.JobId, waiting);
    }

    [Fact]
    public async Task AfterTheFirstOfTwoPurgePasses_TheSlotAfterASegmentRoot_TakesItsSignal()
    {
        var host = new AgentTestHost(agentOptions: Segments<CollectorAgent>(1));
        var (runId, _, _) = await StartAndHalfPurgeTheFirstSegmentAsync(host);

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["alice"], run.State.Deserialize(AgentTestJson.Default.CollectState)!.Answers);
    }

    [Fact]
    public async Task AfterTheFirstOfTwoPurgePasses_AnExecutionCancel_CancelsTheSlotThatWaits()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(1));
        var (runId, _, waiting) = await StartAndHalfPurgeTheFirstSegmentAsync(host);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(waiting)));
        await host.Harness.RunDueAsync();

        Assert.Equal(JobState.Cancelled, (await host.Harness.Store.GetJobAsync(waiting))!.State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AfterTheFirstOfTwoPurgePasses_ARerunOfTheRollOverSlot_IsRefusedAsSegmentClosed()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(1));
        var (runId, rollOver, _) = await StartAndHalfPurgeTheFirstSegmentAsync(host);

        var rerun = await host.Operator.RerunAsync(rollOver, "alice", "redo");

        Assert.Equal((AgentRerunOutcome.SegmentClosed, (Guid?)null), (rerun.Outcome, rerun.RerunId));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.RerunRequested }));
        Assert.Null(await host.Harness.Store.GetJobAsync(LineageIds.Rerun(rollOver)));
    }

    [Fact]
    public async Task AfterTheFirstOfTwoPurgePasses_AnExecutionQuarantine_HoldsTheRunsRecords()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: Segments<CollectorAgent>(1));
        var (runId, rollOver, _) = await StartAndHalfPurgeTheFirstSegmentAsync(host);
        var store = host.Harness.Store;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Execution(rollOver)));
        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.ControlChange }));

        var retention = TimeSpan.FromDays(400);
        await AgentGovernance.PurgeAsync(store, host.Harness.Now + retention + TimeSpan.FromDays(30), retention, CancellationToken.None);

        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.RunStarted }));
    }

    [Fact]
    public async Task AfterTheFirstOfTwoPurgePasses_OverAnEndedRun_ASignalReportsTheRunEnded()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "first"));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);

        Assert.Equal(1, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 1));
        Assert.NotEmpty(await host.SlotsAsync(runId));

        Assert.Equal(AgentSignalResult.RunEnded, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "second"));
    }

    [Fact]
    public async Task ALiveSlotWhoseParentIsMissing_FailsItsLineageWalk()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();
        var waiting = (await host.SlotsAsync(runId)).Single(m => !m.State.IsTerminal());
        var slot = JsonSerializer.Deserialize(waiting.Payload.Span, AgentJson.Default.AgentSlot)!;
        var store = new MissingJobStore(host.Harness.Store, slot.Parent!.Value);

        var walk = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await AgentSlotRunner.LineageAsync(store, waiting.JobId, slot, waiting.State, CancellationToken.None));

        Assert.Contains(slot.Parent!.Value.ToString(), walk.Message);
    }

    /// <summary>A store that has lost job <paramref name="missing"/>, as a store bug or a damaged database would.</summary>
    private sealed class MissingJobStore(IJobStore inner, Guid missing) : DelegatingJobStore(inner), IJobStore
    {
        public new ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
            => jobId == missing ? ValueTask.FromResult<JobRecord?>(null) : Inner.GetJobAsync(jobId, cancellationToken);
    }

    [Fact]
    public async Task AfterTheFirstSegmentIsPurged_GetRunReadsARunWhoseNewRootWaitsForASignal()
    {
        var host = new AgentTestHost(agentOptions: Segments<CollectorAgent>(1));
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
        await host.DrainAsync();

        await PurgeFirstSegmentAsync(host, runId);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (run.Status, run.Wait?.Reason));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(AgentLimits.MaxNodesPerSegment + 1)]
    public void ANodesPerSegmentOutsideItsRange_FailsAtStartup(int nodes)
        => Assert.Contains(
            nameof(AgentLimits.NodesPerSegment),
            Assert.Throws<InvalidOperationException>(() => new AgentTestHost(agentOptions: Segments<CounterAgent>(nodes))).Message);
}
