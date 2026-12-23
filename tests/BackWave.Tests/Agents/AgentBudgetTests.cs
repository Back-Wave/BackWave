using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentBudgetTests
{
    private const string Cents = "cents";

    private static readonly RefundState Refund40 = new("order-7", 40m);

    private static readonly RefundState Refund500 = new("order-7", 500m);

    private static long CentsOf(decimal amount) => (long)(amount * 100);

    /// <summary>The default governance, with every refund spending cents: its bound is its amount plus <paramref name="padding"/>, and its actual what the receipt says.</summary>
    private static Action<GovernanceBuilder> Spending(
        long padding = 0, Func<IssueRefund, long?>? bound = null, Action<GovernanceBuilder>? budgets = null, Func<RefundReceipt, long?>? actual = null)
        => g =>
        {
            AgentTestHost.DefaultGovernance(g);
            g.Spend(Cents, bound ?? (e => CentsOf(e.Amount) + padding), actual ?? (r => CentsOf(r.Amount)));
            budgets?.Invoke(g);
        };

    /// <summary>A refund over 100 needs an approval, and every refund spends its amount in cents, as its bound and its actual.</summary>
    private static void ApprovedSpending(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m || r.Approver is not null
                ? PolicyDecision.Allow
                : PolicyDecision.RequireApproval($"a refund of {r.Effect.Amount} is over 100"))
        .Spend<IssueRefund, RefundReceipt>(Cents, e => CentsOf(e.Amount), r => CentsOf(r.Amount));

    /// <summary>Starts a refund of 500 with a Hard run budget of <paramref name="limit"/> cents and runs it until it waits for its approval.</summary>
    private static async Task<(AgentTestHost Host, Guid RunId, AgentPendingApproval Approval)> AwaitingApprovalAsync(long limit, bool allowControls = false)
    {
        var host = new AgentTestHost(
            gates: allowControls ? AllowBudgets : g => g.AuthorizeBudget = (_, _) => ValueTask.FromResult(true),
            governance: ApprovedSpending, agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, limit)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund500);
        await host.DrainAsync();
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (run.Status, run.Wait?.Reason));
        return (host, runId, run.Wait!.Approval!);
    }

    private static async Task<InboxSignal> ApprovalSignalAsync(AgentTestHost host, Guid runId)
        => Assert.Single(await ((ISignalInboxStore)host.Harness.Store).ListSignalsAsync(runId));

    private static AgentBudgetRequest Request(AgentBudgetScope scope, long limit = 5_000)
        => new() { Scope = scope, Unit = Cents, Mode = BudgetMode.Hard, Limit = limit, Actor = "alice" };

    private static void AllowBudgets(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeBudget = (_, _) => ValueTask.FromResult(true);
    }

    private static Action<Type, AgentOptions> ForRefunder(Action<AgentOptions> configure)
        => (type, options) =>
        {
            if (type == typeof(RefundAgent))
            {
                configure(options);
            }
        };

    private static Action<Type, AgentOptions> ForAgent<TAgent>(Action<AgentOptions> configure)
        => (type, options) =>
        {
            if (type == typeof(TAgent))
            {
                configure(options);
            }
        };

    private static string? OutcomeOf(AgentRun run) => run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome;

    private static async Task<IReadOnlyList<GovernanceRecord>> RecordsAsync(AgentTestHost host, Guid runId, GovernanceRecordKind kind)
        => [.. (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = kind, Limit = 200 })).Select(r => r.Record)];

    /// <summary>Runs the next due slot as <paramref name="workerId"/> and reports its outcome; it must be a slot of <paramref name="runId"/>.</summary>
    private static async Task RunSlotAsync(AgentTestHost host, string workerId, Guid runId)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync(workerId, afterClaim: job =>
        {
            Assert.Equal(runId, job.WorkflowId);
            return Task.CompletedTask;
        });
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, workerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
    }

    private static async Task<BudgetRow?> BudgetAsync(AgentTestHost host, string key)
        => (await host.Harness.Store.GetBudgetsAsync([key])).SingleOrDefault();

    [Fact]
    public async Task AnAgentWithMaxNodeExecutionsOfThree_DoesNotStartAFourthNode_AndTheRunFailsWithLimitExceeded()
    {
        var host = new AgentTestHost(agentOptions: ForAgent<ResearchAgent>(o => o.Limits(l => l.MaxNodeExecutions = 3)));

        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(new ResearchState("budgets", 0, []));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.StartsWith("LimitExceeded", run.FailureReason);
        Assert.Equal(["Plan", "Research", "Evaluate"], host.Log.Runs.Select(r => r.Node));
        Assert.Equal(3, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARetriedNode_CountsAsOneNodeExecution()
    {
        var host = new AgentTestHost(agentOptions: ForAgent<FlipAgent>(o => o.Limits(l => l.MaxNodeExecutions = 2)));

        var runId = await host.Agents.StartAsync<FlipAgent, RouteState>(new RouteState("complete"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal([("Decide", 1), ("After", 1)], host.Log.Runs);
        Assert.Equal(2, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARunPastItsMaxDuration_FailsWithLimitExceeded_AtItsNextNodeStart()
    {
        var host = new AgentTestHost(agentOptions: ForAgent<TickerAgent>(o => o.Limits(l => l.MaxDuration = TimeSpan.FromSeconds(2.5))));

        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 10));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.StartsWith("LimitExceeded", run.FailureReason);
        Assert.Equal(["tick 0", "tick 1", "tick 2"], host.Log.Notes);
    }

    [Fact]
    public async Task AnEffectThatSpends_ChargesWhatItReported_ToTheRunsOwnBudget_AndTheRunTotals()
    {
        var host = new AgentTestHost(governance: Spending(padding: 1_000), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 10_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Equal(4_000, run.Totals.Spend[Cents]);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((BudgetMode.Hard, (long?)10_000, 4_000L, 0L), (budget.Mode, budget.Limit, budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task AnEffectOverItsHardBudget_HoldsTheRunAsBudgetExhausted_DispatchesNothing_AndARaiseResumesIt()
    {
        var host = new AgentTestHost(
            gates: g => g.AuthorizeBudget = (_, _) => ValueTask.FromResult(true),
            governance: Spending(), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 3_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, held.Status);
        Assert.Equal(AgentWaitReason.BudgetExhausted, held.Wait!.Reason);
        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Held, BudgetRules.ExhaustedCode), (decision.Decision!.Value, decision.ReasonCode!));

        var raised = await host.Operator.SetBudgetAsync(new AgentBudgetRequest
        {
            Scope = AgentBudgetScope.Run(runId), Unit = Cents, Mode = BudgetMode.Hard, Limit = 5_000, Actor = "alice",
        });
        await host.DrainAsync();

        Assert.Equal(AgentBudgetSetResult.Changed, raised);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Single(host.Ledger.Calls);
        Assert.Equal(4_000, run.Totals.Spend[Cents]);
        var change = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.BudgetEvent));
        Assert.Equal(("budget-set", "alice"), (change.ReasonCode!, change.Actor!));
    }

    [Fact]
    public async Task AHardBudget_DeniesAnEffectWithNoBound()
    {
        var host = new AgentTestHost(governance: Spending(bound: _ => null), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 10_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, BudgetRules.NoBoundCode), (decision.Decision!.Value, decision.ReasonCode!));
    }

    [Fact]
    public async Task AnActualAboveTheBound_IsChargedInFull_AndRecordedAsBoundExceeded()
    {
        var host = new AgentTestHost(governance: Spending(bound: e => CentsOf(e.Amount) - 500));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(4_000, run.Totals.Spend[Cents]);
        var exceeded = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.BudgetEvent));
        var outcome = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.Outcome));
        Assert.Equal(("bound-exceeded", outcome.RelatedId), (exceeded.ReasonCode!, exceeded.RelatedId));
    }

    [Fact]
    public async Task AKilledAttemptsReservation_IsChargedAtItsBoundByTheSweep_AndItsLateSettleCorrectsItToTheActual()
    {
        var host = new AgentTestHost(governance: Spending(padding: 1_000));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunSlotAsync(host, "propose-worker", runId);
        var key = BudgetRules.RunKey(runId, Cents);
        BudgetRow? atReclaim = null;
        var reclaimed = 0;
        host.Ledger.AfterRefund = () =>
        {
            var expired = host.Harness.Now + AgentTestHost.LeaseDuration;
            reclaimed = AgentGovernance.ReclaimBudgetsAsync(host.Harness.Store, expired, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            atReclaim = host.Harness.Store.GetBudgetsAsync([key]).AsTask().GetAwaiter().GetResult().Single();
        };

        await host.RunAttemptWithoutOutcomeAsync("zombie");

        Assert.Equal(1, reclaimed);
        Assert.Equal((5_000L, 0L), (atReclaim!.Consumed, atReclaim.Reserved));
        Assert.Equal((4_000L, 0L), ((await BudgetAsync(host, key))!.Consumed, (await BudgetAsync(host, key))!.Reserved));
    }

    [Fact]
    public async Task AStoreErrorAtTheExpiryOfUnusedAnswers_AfterAnApprovedSpend_LeavesNoReservationAndNoOpenDispatch()
    {
        var (host, runId, approval) = await AwaitingApprovalAsync(100_000);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var failing = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundExpire = _ => throw new InvalidOperationException("the signal inbox is unreachable"),
        };

        var error = await Record.ExceptionAsync(() => host.RunAttemptWithoutOutcomeAsync("w1", store: failing));

        Assert.Single(host.Ledger.Calls);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((50_000L, 0L), (budget.Consumed, budget.Reserved));
        Assert.Empty(await host.Harness.Store.ListOpenDispatchesAsync(null, 0, 10));
        Assert.Null(error);
    }

    [Fact]
    public async Task ARetryAfterACrash_ReservesAgain_SoItNeverSpendsPastAHardBudget()
    {
        var host = new AgentTestHost(governance: Spending(), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 4_000)));
        host.Ledger.CrashesLeft = 1;

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();
        await AgentGovernance.ReclaimBudgetsAsync(host.Harness.Store, host.Harness.Now, CancellationToken.None);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentWaitReason.BudgetExhausted, run.Wait!.Reason);
        Assert.Single(host.Ledger.Calls);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((4_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task ADefinitionBudget_IsSharedByEveryRunOfTheAgent_AndOutlivesThePurgeOfARun()
    {
        var host = new AgentTestHost(governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Definition("refunder"), Cents, BudgetMode.Hard, 6_000)));

        var first = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();
        var second = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" });
        await host.DrainAsync();

        Assert.Equal("succeeded refund-1", OutcomeOf((await host.Agents.GetRunAsync(first))!));
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(second))!.Wait!.Reason);
        var key = BudgetRules.Key("$definition", "refunder", Cents);
        Assert.Equal(4_000, (await BudgetAsync(host, key))!.Consumed);

        await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 500);

        Assert.Null(await host.Harness.Store.GetWorkflowAsync(first));
        Assert.Null(await BudgetAsync(host, BudgetRules.RunKey(first, Cents)));
        Assert.Equal(4_000, (await BudgetAsync(host, key))!.Consumed);
    }

    [Fact]
    public async Task APerValueBudget_GivesEachTenantItsOwn_AndAnAttributeBudgetTakesItsPlace()
    {
        var host = new AgentTestHost(governance: Spending(budgets: g => g
            .Budget(AgentBudgetScope.EachValueOf("tenant"), Cents, BudgetMode.Hard, 5_000)
            .Budget(AgentBudgetScope.Attribute("tenant", "globex"), Cents, BudgetMode.Hard, 1_000)));
        AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

        var acme = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40, Tenant("acme"));
        var initech = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" }, Tenant("initech"));
        var globex = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-9" }, Tenant("globex"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(acme))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(initech))!.Status);
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(globex))!.Wait!.Reason);
        Assert.Equal(
            [("tenant=acme/cents", 5_000L, 4_000L), ("tenant=initech/cents", 5_000L, 4_000L)],
            (await host.Harness.Store.GetBudgetsAsync(["tenant=acme/cents", "tenant=initech/cents", "tenant=globex/cents"]))
                .Select(b => (b.BudgetKey, b.Limit!.Value, b.Consumed)));
    }

    [Fact]
    public async Task ASettleThatFreesBudget_ResumesTheRunItHeld()
    {
        var host = new AgentTestHost(governance: Spending(padding: 2_000, budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 10_000)));
        var first = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunSlotAsync(host, "propose-worker", first);
        var second = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" });
        AgentRun? whileFirstDispatched = null;
        host.Ledger.AfterRefund = () =>
        {
            host.Ledger.AfterRefund = null;
            host.Harness.RunDueAsync().GetAwaiter().GetResult();
            whileFirstDispatched = host.Agents.GetRunAsync(second).AsTask().GetAwaiter().GetResult();
        };

        await RunSlotAsync(host, "dispatch-worker", first);
        await host.DrainAsync();

        Assert.Equal(AgentWaitReason.BudgetExhausted, whileFirstDispatched!.Wait!.Reason);

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(first))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(second))!.Status);
        Assert.Equal(8_000, (await BudgetAsync(host, BudgetRules.Key("$all", "*", Cents)))!.Consumed);
    }

    [Fact]
    public async Task AReleaseThatFreesBudget_ResumesTheRunItHeld()
    {
        var host = new AgentTestHost(governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 6_000)));
        var released = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var held = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 30m));
        await RunSlotAsync(host, "propose-worker", released);
        await RunSlotAsync(host, "propose-worker", held);
        AgentRun? whileReserved = null;
        host.Ledger.CreateFailuresLeft = 1;
        host.Ledger.BeforeCreate = () =>
        {
            host.Ledger.BeforeCreate = null;
            RunSlotAsync(host, "held-worker", held).GetAwaiter().GetResult();
            whileReserved = host.Agents.GetRunAsync(held).AsTask().GetAwaiter().GetResult();
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAttemptWithoutOutcomeAsync("releasing-worker"));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentWaitReason.BudgetExhausted, whileReserved!.Wait!.Reason);
        Assert.Equal("succeeded refund-1", OutcomeOf((await host.Agents.GetRunAsync(held))!));
        var budget = (await BudgetAsync(host, BudgetRules.Key("$all", "*", Cents)))!;
        Assert.Equal((3_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task ARunHeldOnOneBudget_ThatASettleFreesBeforeItsHoldIsWritten_HoldsOnTheNextBudgetThatBlocksIt_AndItsRaiseResumesIt()
    {
        var host = new AgentTestHost(
            gates: AllowBudgets,
            governance: Spending(padding: 1_000, budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 6_000)),
            agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 3_000)));
        var settled = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 10m));
        var held = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" });
        await RunSlotAsync(host, "propose-worker", settled);
        await RunSlotAsync(host, "propose-worker", held);
        using var dispatched = new SemaphoreSlim(0);
        using var settle = new SemaphoreSlim(0);
        host.Ledger.AfterRefund = () =>
        {
            host.Ledger.AfterRefund = null;
            dispatched.Release();
            settle.Wait();
        };
        var settling = Task.Run(() => RunSlotAsync(host, "settle-worker", settled));
        await dispatched.WaitAsync();
        var holding = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundHold = async hold =>
            {
                settle.Release();
                await settling;
                return await hold();
            },
        };

        var attempt = await host.RunAttemptWithoutOutcomeAsync("held-worker", store: holding);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "held-worker", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        await host.DrainAsync();

        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(held))!.Wait!.Reason);
        Assert.Equal(2, (await RecordsAsync(host, held, GovernanceRecordKind.EffectDecision)).Count(d => d.Decision == GovernanceDecision.Held));

        await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Run(held)));
        await host.DrainAsync();

        Assert.Equal("succeeded refund-2", OutcomeOf((await host.Agents.GetRunAsync(held))!));
    }

    [Fact]
    public async Task AJoinHeldAtItsStart_CountsItsBranchesOnce_WhenTheLiftResumesIt()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy: entropy, gates: AgentTestHost.AllowEverything, agentOptions: ForAgent<SurveyAgent>(o => o.Limits(l => l.MaxNodeExecutions = 6)));
        var join = LineageIds.Derive(LineageIds.Derive(entropy.RootSlotId, LineageIds.Next), LineageIds.Join);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Execution(join), RunId = runId, Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(6, run.Totals.NodeExecutions);
    }

    public static TheoryData<string, Func<RefundReceipt, long?>> UnreadableActuals => new()
    {
        { "throws", _ => throw new InvalidCastException("not a receipt") },
        { "negative", _ => -1 },
    };

    [Theory]
    [MemberData(nameof(UnreadableActuals))]
    public async Task AnActualThatCannotBeRead_ChargesTheBound_AndTheDispatchStillSucceedsOnce(string _, Func<RefundReceipt, long?> actual)
    {
        var host = new AgentTestHost(governance: Spending(padding: 1_000, actual: actual), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 10_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        Assert.Single(host.Ledger.Calls);
        Assert.Equal(5_000, run.Totals.Spend[Cents]);
        var unreadable = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.BudgetEvent));
        Assert.Equal("actual-unreadable", unreadable.ReasonCode);
    }

    public static TheoryData<string, Func<IssueRefund, long?>> UnreadableBounds => new()
    {
        { "throws", _ => throw new InvalidCastException("not a refund") },
        { "negative", _ => -1 },
    };

    [Theory]
    [MemberData(nameof(UnreadableBounds))]
    public async Task ABoundThatCannotBeRead_DeniesTheEffectOnce_AndDispatchesNothing(string _, Func<IssueRefund, long?> bound)
    {
        var host = new AgentTestHost(governance: Spending(bound: bound), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Soft, 10_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied: ", OutcomeOf(run));
        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "budget-bound-unreadable"), (decision.Decision!.Value, decision.ReasonCode!));
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((0L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Theory]
    [MemberData(nameof(UnreadableBounds))]
    public async Task AnEffectThatNeedsAnApproval_AndWhoseBoundCannotBeRead_IsDeniedBeforeAnyoneIsAsked(string _, Func<IssueRefund, long?> bound)
    {
        var host = new AgentTestHost(governance: g => g
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r => r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("every refund needs one"))
            .Spend<IssueRefund, RefundReceipt>(Cents, bound, r => CentsOf(r.Amount)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund500);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied: ", OutcomeOf(run));
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "budget-bound-unreadable"), (decision.Decision!.Value, decision.ReasonCode!));
    }

    [Fact]
    public async Task AReleaseWhoseWakeupFails_StillThrowsTheErrorThatEndedTheAttempt()
    {
        var host = new AgentTestHost(governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 6_000)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunSlotAsync(host, "propose-worker", runId);
        host.Ledger.CreateFailuresLeft = 1;
        var failingScans = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { FailHoldScans = true };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAttemptWithoutOutcomeAsync("releasing-worker", store: failingScans));

        Assert.Equal("The refund handler could not be created.", thrown.Message);
        var budget = (await BudgetAsync(host, BudgetRules.Key("$all", "*", Cents)))!;
        Assert.Equal((0L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task ASettleWhoseWakeupFails_StillCompletesTheDispatchedStep()
    {
        var host = new AgentTestHost(governance: Spending(padding: 2_000, budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 10_000)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await RunSlotAsync(host, "propose-worker", runId);
        var failingScans = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { FailHoldScans = true };

        var attempt = await host.RunAttemptWithoutOutcomeAsync("settling-worker", store: failingScans);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "settling-worker", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        await host.DrainAsync();

        Assert.Equal("succeeded refund-1", OutcomeOf((await host.Agents.GetRunAsync(runId))!));
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task AReleaseOnASoftBudget_DoesNotWakeTheRunItHolds_AsAReleaseNeverLowersWhatItConsumed()
    {
        var host = new AgentTestHost(governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Soft, 6_000)));
        var released = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var spender = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 60m));
        var held = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-9", 40m));
        await RunSlotAsync(host, "propose-worker", released);
        await RunSlotAsync(host, "propose-worker", spender);
        await RunSlotAsync(host, "propose-worker", held);
        host.Ledger.BeforeCreate = () =>
        {
            host.Ledger.BeforeCreate = null;
            RunSlotAsync(host, "spending-worker", spender).GetAwaiter().GetResult();
            RunSlotAsync(host, "held-worker", held).GetAwaiter().GetResult();
            host.Ledger.CreateFailuresLeft = 1;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAttemptWithoutOutcomeAsync("releasing-worker"));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(held))!.Wait!.Reason);
        Assert.Equal(1, (await RecordsAsync(host, held, GovernanceRecordKind.EffectDecision)).Count(d => d.Decision == GovernanceDecision.Held));
        var budget = (await BudgetAsync(host, BudgetRules.Key("$all", "*", Cents)))!;
        Assert.Equal((6_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task AReleaseOnABudgetDeclaredSoftThatAnOperatorSetHard_WakesTheRunItHolds()
    {
        var host = new AgentTestHost(
            gates: AllowBudgets,
            governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Soft, 6_000)));
        Assert.Equal(AgentBudgetSetResult.Created, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Global, limit: 6_000)));
        await host.DrainAsync();
        var released = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var held = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-9" });
        await RunSlotAsync(host, "propose-worker", released);
        await RunSlotAsync(host, "propose-worker", held);
        host.Ledger.BeforeCreate = () =>
        {
            host.Ledger.BeforeCreate = null;
            RunSlotAsync(host, "held-worker", held).GetAwaiter().GetResult();
            host.Ledger.CreateFailuresLeft = 1;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunAttemptWithoutOutcomeAsync("releasing-worker"));
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(held))!.Wait!.Reason);
        await host.Harness.RunDueAsync();

        Assert.Null((await host.Agents.GetRunAsync(held))!.Wait);
        Assert.Equal(1, (await RecordsAsync(host, held, GovernanceRecordKind.EffectDecision)).Count(d => d.Decision == GovernanceDecision.Held));
    }

    [Fact]
    public async Task AnAttemptThatEndsBetweenItsReservationAndTheDispatch_ReleasesTheReservation_SoItsRetryFits()
    {
        var host = new AgentTestHost(governance: Spending(), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 4_000)));
        host.Ledger.CreateFailuresLeft = 1;

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Single(host.Ledger.Calls);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((4_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task SettlesWhileAResumePassWaits_EnqueueNoSecondPass()
    {
        var host = new AgentTestHost(governance: Spending(padding: 500, budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 10_000)));
        var first = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        var second = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" });
        var held = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-9" });
        foreach (var run in new[] { first, second, held })
        {
            await RunSlotAsync(host, "propose-worker", run);
        }
        host.Ledger.AfterRefund = () =>
        {
            host.Ledger.AfterRefund = () =>
            {
                host.Ledger.AfterRefund = null;
                RunSlotAsync(host, "held-worker", held).GetAwaiter().GetResult();
            };
            RunSlotAsync(host, "second-worker", second).GetAwaiter().GetResult();
        };

        await RunSlotAsync(host, "first-worker", first);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(first))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(second))!.Status);
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(held))!.Wait!.Reason);
        Assert.Single(await host.Harness.Store.ListJobsAsync(new JobQuery()), j => j.WireName == AgentControlSweep.WireName);
        Assert.Equal(2, (await RecordsAsync(host, held, GovernanceRecordKind.EffectDecision)).Count(d => d.Decision == GovernanceDecision.Held));
    }

    [Fact]
    public async Task ARunWithABudgetOfItsOwn_HasItsBudgetFromItsStart()
    {
        var host = new AgentTestHost(governance: Spending(), agentOptions: ForRefunder(o => o.Budget(Cents, BudgetMode.Hard, 10_000)));

        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);

        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((BudgetMode.Hard, (long?)10_000, 0L, (Guid?)runId), (budget.Mode, budget.Limit, budget.Consumed, budget.WorkflowId));
    }

    [Fact]
    public async Task AnApprovedSpendingEffect_WhoseApprovalAnotherActionUsed_IsDeniedAtItsReservation_AndReservesNothing()
    {
        var (host, runId, approval) = await AwaitingApprovalAsync(limit: 100_000);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        var signal = await ApprovalSignalAsync(host, runId);
        var store = host.Harness.Store;
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "other-effect", ReadOnlyMemory<byte>.Empty, "elsewhere", host.Harness.Now), host.Harness.Now);
        var other = Assert.Single(await store.ClaimAsync(new ClaimRequest("other-worker", ["elsewhere"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(
            new GovernanceRecord
            {
                RecordId = GovernanceRecordIds.Derive(other.JobId, GovernanceRecordKind.EffectDecision, other.Attempt),
                Kind = GovernanceRecordKind.EffectDecision,
                ExecutionId = other.JobId,
                Attempt = other.Attempt,
                ActionId = Guid.NewGuid(),
                Decision = GovernanceDecision.Allow,
                ApprovalId = signal.SignalId,
                ControlEpoch = await store.ReadControlEpochAsync(),
            },
            host.Harness.Now));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("denied: ", OutcomeOf(run));
        var decision = (await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision))[^1];
        Assert.Equal((GovernanceDecision.Deny, "approval-used"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Empty(host.Ledger.Calls);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((0L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task AnApprovedSpendingEffect_ReservesOnlyAfterItsApproval_AndARetryReservesAgainUnderTheSameApproval()
    {
        var (host, runId, approval) = await AwaitingApprovalAsync(limit: 100_000);
        var key = BudgetRules.RunKey(runId, Cents);
        var waiting = (await BudgetAsync(host, key))!;
        Assert.Equal((0L, 0L), (waiting.Consumed, waiting.Reserved));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        host.Ledger.CrashesLeft = 1;

        await host.DrainAsync();
        await AgentGovernance.ReclaimBudgetsAsync(host.Harness.Store, host.Harness.Now, CancellationToken.None);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = await ApprovalSignalAsync(host, runId);
        var allows = (await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal([(1, signal.SignalId), (2, signal.SignalId)], allows.Select(a => (a.Attempt!.Value, a.ApprovalId!.Value)));
        Assert.Single(host.Ledger.Refunds);
        var budget = (await BudgetAsync(host, key))!;
        Assert.Equal((100_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task ANewExecutionOfAnApprovedSpendingEffect_ReservesAgainUnderTheSameApproval_AfterAKillAndAHold()
    {
        var (host, runId, approval) = await AwaitingApprovalAsync(limit: 100_000, allowControls: true);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        host.Ledger.CrashesLeft = 1;
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("killed-worker"));
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        await AgentGovernance.ReclaimBudgetsAsync(host.Harness.Store, host.Harness.Now + AgentTestHost.LeaseDuration, CancellationToken.None);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = await ApprovalSignalAsync(host, runId);
        var allows = (await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision)).Where(d => d.Decision == GovernanceDecision.Allow).ToList();
        Assert.Equal(2, allows.Count);
        Assert.NotEqual(allows[0].ExecutionId, allows[1].ExecutionId);
        Assert.All(allows, a => Assert.Equal((signal.SignalId, approval.ActionId), (a.ApprovalId!.Value, a.ActionId!.Value)));
        Assert.Single(host.Ledger.Refunds);
        var budget = (await BudgetAsync(host, BudgetRules.RunKey(runId, Cents)))!;
        Assert.Equal((100_000L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task AnApprovedRunHeldForBudget_KeepsItsApproval_WhenARaiseResumesItAfterTheApprovalDeadline()
    {
        var (host, runId, approval) = await AwaitingApprovalAsync(limit: 30_000);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.DrainAsync();
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted), (held.Status, held.Wait!.Reason));
        Assert.Empty(host.Ledger.Calls);
        await host.Harness.AdvanceAsync(TimeSpan.FromDays(8));

        Assert.Equal(AgentBudgetSetResult.Changed, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Run(runId), limit: 60_000)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal("succeeded refund-1", OutcomeOf(run));
        var signal = await ApprovalSignalAsync(host, runId);
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal(
            [GovernanceDecision.RequireApproval, GovernanceDecision.Held, GovernanceDecision.Allow],
            decisions.Select(d => d.Decision!.Value));
        Assert.Equal(("bob", signal.SignalId), (signal.Sender, decisions[^1].ApprovalId!.Value));
        Assert.Single(host.Ledger.Refunds);
        Assert.Equal(50_000, run.Totals.Spend[Cents]);
    }

    [Fact]
    public async Task ABudgetChangeForARunThatDoesNotExist_IsNotFound_AndRecordsNothing()
    {
        var host = new AgentTestHost(gates: AllowBudgets, governance: Spending());
        var missing = Guid.NewGuid();

        Assert.Equal(AgentBudgetSetResult.NotFound, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Run(missing))));

        Assert.Null(await BudgetAsync(host, BudgetRules.RunKey(missing, Cents)));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Kind = GovernanceRecordKind.BudgetEvent }));
    }

    [Fact]
    public async Task ABudgetChangeAtAScopeNoDeclaredBudgetMatches_IsUndeclared_AndRecordsNothing()
    {
        var host = new AgentTestHost(gates: AllowBudgets, governance: Spending(budgets: g => g
            .Budget(AgentBudgetScope.EachValueOf("tenant"), Cents, BudgetMode.Hard, 5_000)
            .Budget(AgentBudgetScope.Global, Cents, BudgetMode.Soft, 100_000)));

        Assert.Equal(AgentBudgetSetResult.Undeclared, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Attribute("region", "eu"))));
        Assert.Equal(AgentBudgetSetResult.Undeclared, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Definition("refunder"))));
        Assert.Equal(AgentBudgetSetResult.Undeclared, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Global) with { Unit = "tokens" }));
        Assert.Empty(await host.Harness.Store.GetBudgetsAsync(["region=eu/cents", "$definition=refunder/cents", "$all=*/tokens"]));
        Assert.Empty(await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Kind = GovernanceRecordKind.BudgetEvent }));

        Assert.Equal(AgentBudgetSetResult.Created, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Attribute("tenant", "acme"))));
        Assert.Equal(AgentBudgetSetResult.Created, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Global)));
    }

    [Fact]
    public async Task TheSameBudgetChangeTwice_EnqueuesOneResumePass_AndTwoChangesEnqueueTwo()
    {
        var host = new AgentTestHost(gates: AllowBudgets, governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 3_000)));
        var change = Request(AgentBudgetScope.Global, limit: 6_000);

        Assert.Equal(AgentBudgetSetResult.Created, await host.Operator.SetBudgetAsync(change));
        Assert.Equal(AgentBudgetSetResult.Unchanged, await host.Operator.SetBudgetAsync(change));
        Assert.Equal(1, await PassesAsync(host));

        Assert.Equal(AgentBudgetSetResult.Changed, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Global, limit: 7_000)));
        Assert.Equal(2, await PassesAsync(host));
    }

    [Fact]
    public async Task AChangeAppliedAgainAfterAnotherChange_ResumesTheRunsTheOtherChangeHeld()
    {
        var host = new AgentTestHost(gates: AllowBudgets, governance: Spending(budgets: g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 3_000)));
        var raise = Request(AgentBudgetScope.Global, limit: 10_000);
        var first = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40);
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(first))!.Wait!.Reason);
        Assert.Equal(AgentBudgetSetResult.Created, await host.Operator.SetBudgetAsync(raise));
        await host.DrainAsync();
        Assert.Equal("succeeded refund-1", OutcomeOf((await host.Agents.GetRunAsync(first))!));

        Assert.Equal(AgentBudgetSetResult.Changed, await host.Operator.SetBudgetAsync(Request(AgentBudgetScope.Global, limit: 5_000)));
        var second = await host.Agents.StartAsync<RefundAgent, RefundState>(Refund40 with { Order = "order-8" });
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.BudgetExhausted, (await host.Agents.GetRunAsync(second))!.Wait!.Reason);

        Assert.Equal(AgentBudgetSetResult.Changed, await host.Operator.SetBudgetAsync(raise));
        await host.DrainAsync();

        Assert.Equal("succeeded refund-2", OutcomeOf((await host.Agents.GetRunAsync(second))!));
    }

    private static async Task<int> PassesAsync(AgentTestHost host)
        => (await host.Harness.Store.ListJobsAsync(new JobQuery())).Count(j => j.WireName == AgentControlSweep.WireName);

    [Fact]
    public void AChildRunsSpend_DrawsOnEveryAncestorRunsBudget()
    {
        var parent = Guid.NewGuid();
        var grandparent = Guid.NewGuid();
        var child = new AgentSeed(
            Guid.NewGuid(), "refunder", 1, "default", "refunder", null, null, new Dictionary<string, string>(), 0, DateTimeOffset.UnixEpoch, new byte[32],
            StateAddress.Of(new byte[32], [1]));

        var lines = BudgetRules.Lines(child, child.RunId, Cents, [new RunBudget(Cents, BudgetMode.Hard, 100)], [], [parent, grandparent]);

        Assert.Equal(
            new[] { BudgetRules.RunKey(child.RunId, Cents), BudgetRules.RunKey(parent, Cents), BudgetRules.RunKey(grandparent, Cents) }.Order(StringComparer.Ordinal),
            lines.Select(l => l.BudgetKey));
        Assert.Equal((BudgetMode.Hard, (long?)100), lines.Single(l => l.BudgetKey == BudgetRules.RunKey(child.RunId, Cents)) is var own ? (own.Mode, own.Limit) : default);
    }

    [Fact]
    public void AFanOutThatWouldPassMaxNodeExecutions_StartsNoneOfItsBranches()
    {
        var limits = new AgentLimits { MaxNodeExecutions = 4 };
        var state = StateAddress.Of(new byte[32], [1]);
        var fork = new SlotWork.Fork([new BranchRoute("a", "A", state), new BranchRoute("b", "B", state)], new Route("Join", state));

        Assert.Null(BudgetRules.Exceeded(limits, fork, 2, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        Assert.StartsWith("LimitExceeded", BudgetRules.Exceeded(limits, fork, 3, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
    }
}
