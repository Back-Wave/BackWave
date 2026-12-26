using System.Text;
using System.Text.Json.Nodes;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Tests.Agents;

public sealed class AgentRunListTests
{
    private const string Cents = "cents";

    private static readonly ApprovalState Forever = new("forever", null);

    private static void AllowAll(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeViewRuns = gates.AuthorizeBudget = (_, _) => ValueTask.FromResult(true);
    }

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static AgentStartOptions With(params (string Key, string Value)[] pairs)
        => new() { Attributes = pairs.Aggregate(ScopeAttributes.Empty, (attributes, pair) => attributes.With(pair.Key, pair.Value)) };

    private static void ApprovedSpending(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m || r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("over 100"))
        .Spend<IssueRefund, RefundReceipt>(Cents, e => (long)(e.Amount * 100), r => (long)(r.Amount * 100));

    private static void SmallRefundBudget(Type type, AgentOptions options)
    {
        if (type == typeof(RefundAgent))
        {
            options.Budget(Cents, BudgetMode.Hard, 3_000);
        }
    }

    private static async Task<IReadOnlyList<AgentRunSummary>> ListAllAsync(AgentTestHost host, AgentRunFilter? filter = null)
        => (await host.Monitor.ListRunsAsync(
            new AgentRunListQuery { Filter = filter ?? new AgentRunFilter(), Limit = Math.Min(200, host.Harness.Store.Bounds.MaxMonitorPageSize) })).Runs;

    private static async Task<AgentRunSummary> RowAsync(AgentTestHost host, Guid runId)
        => Assert.Single(await ListAllAsync(host), run => run.RunId == runId);

    [Fact]
    public async Task AStartedRun_ListsRunningWithNoNodes_AndAfterOnePassEachEndedRunListsHowAndWhenItEnded()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var completed = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        var failed = await host.Agents.StartAsync<RefuseAgent, RouteState>(new RouteState(new string('x', 503) + "\U0001F600 and more"));
        var cancelled = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        var drained = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));

        foreach (var runId in new[] { completed, failed, cancelled, drained })
        {
            var started = await RowAsync(host, runId);
            Assert.Equal((AgentRunStatus.Running, 0, (AgentRunWait?)null, (DateTimeOffset?)null), (started.Status, started.NodeExecutions, started.Wait, started.EndedAt));
        }

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(cancelled)));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(drained)));
        await host.DrainAsync();
        await host.RefreshAsync();

        foreach (var (runId, status) in new[]
                 {
                     (completed, AgentRunStatus.Completed), (failed, AgentRunStatus.Failed), (cancelled, AgentRunStatus.Cancelled), (drained, AgentRunStatus.Drained),
                 })
        {
            var live = (await host.Agents.GetRunAsync(runId))!;
            var row = await RowAsync(host, runId);
            Assert.Equal(status, live.Status);
            Assert.Equal(
                (status, live.EndedAt, live.Totals.NodeExecutions, (AgentRunWait?)null, live.StartedAt, host.Harness.Now),
                (row.Status, row.EndedAt, row.NodeExecutions, row.Wait, row.StartedAt, row.RefreshedAt));
            Assert.NotNull(row.EndedAt);
        }
        Assert.Equal(2, (await RowAsync(host, completed)).NodeExecutions);
        var reason = (await host.Agents.GetRunAsync(failed))!.FailureReason!;
        Assert.True(reason.Length > RunSummaryValues.MaxFailureReasonLength);
        Assert.Equal(reason[..(RunSummaryValues.MaxFailureReasonLength - 1)], (await RowAsync(host, failed)).FailureReason);
    }

    [Fact]
    public async Task ARunWhoseTextHoldsNul_StartsAndLists_WithTheReplacementCharacterInItsPlace()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var failed = await host.Agents.StartAsync<RefuseAgent, RouteState>(
            new RouteState("bo\0om"), new AgentStartOptions { Principal = "al\0ice", Subject = "tick\0et" });

        var started = await RowAsync(host, failed);
        await host.DrainAsync();
        await host.RefreshAsync();

        var row = await RowAsync(host, failed);
        Assert.Equal(("al�ice", "tick�et"), (started.Principal, started.Subject));
        Assert.Equal((AgentRunStatus.Failed, "al�ice", "tick�et"), (row.Status, row.Principal, row.Subject));
        Assert.Equal((await host.Agents.GetRunAsync(failed))!.FailureReason!.Replace('\0', '�'), row.FailureReason);
        Assert.DoesNotContain('\0', row.FailureReason!);
    }

    [Fact]
    public async Task ARunWhoseTextHoldsAnUnpairedSurrogate_StartsAndLists_WithTheReplacementCharacterInItsPlace()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var failed = await host.Agents.StartAsync<RefuseAgent, RouteState>(
            new RouteState("start"), new AgentStartOptions { Principal = "al\uD83Dice\U0001F600", Subject = "\uDE00ticket\uD83D" });

        var started = await RowAsync(host, failed);
        await host.DrainAsync();
        await host.RefreshAsync();

        var row = await RowAsync(host, failed);
        Assert.Equal(("al�ice\U0001F600", "�ticket�"), (started.Principal, started.Subject));
        Assert.Equal((AgentRunStatus.Failed, "al�ice\U0001F600", "�ticket�"), (row.Status, row.Principal, row.Subject));
    }

    private static async Task<(AgentTestHost Host, Dictionary<string, Guid> Runs)> EveryKindOfRunAsync()
    {
        var host = new AgentTestHost(gates: AllowAll, governance: ApprovedSpending, agentOptions: SmallRefundBudget);
        var runs = new Dictionary<string, Guid>();

        runs["held branch"] = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        foreach (var _ in new[] { "Plan", "fork" })
        {
            var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
        var web = (await host.Agents.GetRunAsync(runs["held branch"]))!.Pending.Single(p => p.Branch == "web").ExecutionId;
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));

        runs["completed"] = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        runs["failed"] = await host.Agents.StartAsync<RefuseAgent, RouteState>(new RouteState("start"));
        runs["delay"] = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        runs["signal"] = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        runs["quarantined signal"] = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        runs["approval"] = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        runs["budget"] = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 40m));
        runs["child"] = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        runs["paused"] = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runs["paused"])));
        await host.DrainAsync();
        runs["ward"] = (await host.Agents.GetRunAsync(runs["child"]))!.Wait!.ChildRunId!.Value;
        await host.RefreshAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runs["quarantined signal"])));
        runs["running"] = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        await host.RefreshAsync();
        return (host, runs);
    }

    [Theory]
    [InlineData("delay", AgentWaitReason.Delay)]
    [InlineData("signal", AgentWaitReason.Signal)]
    [InlineData("approval", AgentWaitReason.Approval)]
    [InlineData("child", AgentWaitReason.Child)]
    [InlineData("ward", AgentWaitReason.Signal)]
    [InlineData("held branch", AgentWaitReason.Paused)]
    [InlineData("paused", AgentWaitReason.Paused)]
    [InlineData("quarantined signal", AgentWaitReason.Quarantined)]
    [InlineData("budget", AgentWaitReason.BudgetExhausted)]
    public async Task AWaitingRun_ListsWhatItWaitsFor_AndSinceWhen(string kind, AgentWaitReason reason)
    {
        var (host, runs) = await EveryKindOfRunAsync();

        var live = (await host.Agents.GetRunAsync(runs[kind]))!;
        var row = await RowAsync(host, runs[kind]);

        Assert.Equal((AgentRunStatus.Waiting, reason), (live.Status, live.Wait!.Reason));
        Assert.Equal((AgentRunStatus.Waiting, reason), (row.Status, row.Wait!.Reason));
        Assert.InRange(row.Wait.Since!.Value, row.StartedAt, host.Harness.Now);
        Assert.Equal((live.Totals.NodeExecutions, (DateTimeOffset?)null), (row.NodeExecutions, row.EndedAt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunABudgetHolds_ListsTheBudgetThatHoldsIt_AsItsRunPageReadsIt_AndARefreshAfterItEndsClearsIt(bool readBefore)
    {
        var host = new AgentTestHost(gates: AllowAll, governance: ApprovedSpending, agentOptions: SmallRefundBudget);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 40m));
        if (readBefore)
        {
            await host.RefreshAsync();
            Assert.Null((await RowAsync(host, runId)).BudgetHold);
        }
        await host.DrainAsync();
        await host.RefreshAsync();

        var row = await RowAsync(host, runId);
        var read = Assert.IsType<AgentRunRead.Projected>(await host.Monitor.ReadRunAsync(runId, CancellationToken.None));
        Assert.Equal(AgentWaitReason.BudgetExhausted, row.Wait!.Reason);
        Assert.Equal(new BudgetHold("payments.refund", AgentBudgetScope.Run(runId), Cents, 4_000), row.BudgetHold);
        Assert.Equal(read.BudgetHold, row.BudgetHold);
        var stored = (await StoredAsync(host, runId)).BudgetHold!;
        Assert.Equal((runId.ToString("D"), row.Wait.Since), (stored.ScopeValue, (DateTimeOffset?)stored.Since));

        await host.Operator.SetBudgetAsync(new AgentBudgetRequest
        {
            Scope = AgentBudgetScope.Run(runId), Unit = Cents, Mode = BudgetMode.Hard, Limit = 5_000, Actor = "alice",
        });
        await host.DrainAsync();
        await host.RefreshAsync();

        Assert.Equal((AgentRunStatus.Completed, (BudgetHold?)null), ((await RowAsync(host, runId)).Status, (await RowAsync(host, runId)).BudgetHold));
        Assert.Null((await StoredAsync(host, runId)).BudgetHold);
    }

    [Fact]
    public async Task AStoredHold_ListsOnlyWhileTheRowWaitsOnABudget_SinceTheTimeTheHoldWasRead()
    {
        var host = new AgentTestHost(gates: AllowAll, governance: ApprovedSpending, agentOptions: SmallRefundBudget);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 40m));
        await host.DrainAsync();
        await host.RefreshAsync();
        var stored = await StoredAsync(host, runId);
        var row = new RunSummaryRow(stored, host.Harness.Now);

        Assert.NotNull(AgentRunSummaries.View(row).BudgetHold);
        Assert.Null(AgentRunSummaries.View(row with { Summary = stored with { WaitingSince = stored.WaitingSince!.Value.AddTicks(1) } }).BudgetHold);
        Assert.Null(AgentRunSummaries.View(row with { Summary = stored with { WaitReason = (int)AgentWaitReason.Approval } }).BudgetHold);
        Assert.Null(AgentRunSummaries.View(row with { Summary = stored with { Status = (int)AgentRunStatus.Completed, WaitReason = null, WaitingSince = null } }).BudgetHold);
    }

    [Fact]
    public async Task ARowABudgetHeldBeforeTheHoldColumns_NamesItsBudget_AfterTheFirstPassOfAHost()
    {
        var host = new AgentTestHost(gates: AllowAll, governance: ApprovedSpending, agentOptions: SmallRefundBudget);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 40m));
        await host.DrainAsync();
        await host.RefreshAsync();
        var store = host.Harness.Store;
        await store.MarkRunsDirtyAsync([runId]);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var claimed = Assert.Single(await store.ClaimDirtyRunSummariesAsync(
            new DirtyRunSummaryQuery { RefreshedBefore = host.Harness.Now, StaleBefore = host.Harness.Now }, host.Harness.Now));
        Assert.Equal([true], await store.WriteRunSummariesAsync(
            [new RunSummaryWrite((await StoredAsync(host, runId)) with { BudgetHold = null }, claimed.Version, null, claimed.WalkFrom)], host.Harness.Now));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        Assert.Null((await RowAsync(host, runId)).BudgetHold);

        await host.RefresherOver(store).PassAsync(CancellationToken.None);

        Assert.Equal(new BudgetHold("payments.refund", AgentBudgetScope.Run(runId), Cents, 4_000), (await RowAsync(host, runId)).BudgetHold);
    }

    [Fact]
    public async Task ARowThatNamesTheBudgetHoldingIt_IsNotReread_OnTheFirstPassOfAHost()
    {
        var host = new AgentTestHost(gates: AllowAll, governance: ApprovedSpending, agentOptions: SmallRefundBudget);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 40m));
        await host.DrainAsync();
        await host.RefreshAsync();
        var store = host.Harness.Store;
        var refreshedAt = (await StoredRowAsync(host, runId)).RefreshedAt;
        Assert.NotNull((await RowAsync(host, runId)).BudgetHold);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);

        await host.RefresherOver(store).PassAsync(CancellationToken.None);

        Assert.Equal(refreshedAt, (await StoredRowAsync(host, runId)).RefreshedAt);
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(39, false)]
    public void AHold_FitsTheStore_OnlyWhenEachTextIsWithinTheGovernanceTextBound(int maxText, bool fits)
    {
        var hold = new RunSummaryBudgetHold
        {
            Effect = "payments.refund", ScopeKey = "tenant", ScopeValue = new string('a', 40), Unit = Cents, Bound = 1, Since = DateTimeOffset.UnixEpoch,
        };

        Assert.Equal(fits, AgentRunSummaries.Fits(hold, new StoreBounds { MaxGovernanceTextLength = maxText }));
    }

    private static async Task<RunSummaryValues> StoredAsync(AgentTestHost host, Guid runId)
        => (await StoredRowAsync(host, runId)).Summary;

    private static async Task<RunSummaryRow> StoredRowAsync(AgentTestHost host, Guid runId)
        => Assert.Single(await host.Harness.Store.ListRunSummariesAsync(new RunSummaryQuery { Limit = 200 }), r => r.Summary.RunId == runId);

    [Fact]
    public async Task AWaitingRun_HasWaitedSinceTheSlotThatPutItInItsWaitCommitted()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10.5));
        await host.RefreshAsync();

        var delayed = (await RowAsync(host, runId)).Wait!;
        Assert.Equal(new AgentRunWait(AgentWaitReason.Delay, await LastCommitAsync()), delayed);
        Assert.True(delayed.Since > (await RowAsync(host, runId)).StartedAt);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        await host.RefreshAsync();

        var paused = (await RowAsync(host, runId)).Wait!;
        Assert.Equal(new AgentRunWait(AgentWaitReason.Paused, await LastCommitAsync()), paused);
        Assert.True(paused.Since > delayed.Since);

        async Task<DateTimeOffset?> LastCommitAsync()
            => (await host.SlotsAsync(runId)).Where(slot => slot.State == JobState.Succeeded).MaxBy(slot => slot.Sequence)!.TerminalAt;
    }

    [Fact]
    public async Task NeedsAttention_ListsAndCountsExactlyTheRunsThatWaitForAPerson_AndTheFailedOnes()
    {
        var (host, runs) = await EveryKindOfRunAsync();
        var filter = new AgentRunFilter { NeedsAttention = true };

        var listed = (await ListAllAsync(host, filter)).Select(run => run.RunId).ToHashSet();

        string[] attention = ["approval", "paused", "held branch", "quarantined signal", "budget", "failed"];
        Assert.Equal(attention.Select(kind => runs[kind]).ToHashSet(), listed);
        Assert.Equal(new AgentRunCount(attention.Length, AtLeast: false), await host.Monitor.CountRunsAsync(filter));
        foreach (var (kind, runId) in runs)
        {
            Assert.Equal(attention.Contains(kind), (await RowAsync(host, runId)).NeedsAttention);
        }
        Assert.Equal(AgentRunStatus.Running, (await RowAsync(host, runs["running"])).Status);
        Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runs["completed"])).Status);
    }

    [Fact]
    public async Task TheCountsByStatus_EqualTheCountOfEachStatusWaitReasonAndNeedsAttention_ForEveryRunAndForAFilter()
    {
        var (host, runs) = await EveryKindOfRunAsync();

        foreach (var filter in new[] { new AgentRunFilter(), new AgentRunFilter { Agent = "refund" }, new AgentRunFilter { Status = AgentRunStatus.Waiting } })
        {
            var counts = await host.Monitor.CountRunsByStatusAsync(filter);

            Assert.Equal(await host.Monitor.CountRunsAsync(filter), counts.All);
            Assert.Equal(await host.Monitor.CountRunsAsync(filter with { NeedsAttention = true }), counts.NeedsAttention);
            Assert.Equal(Enum.GetValues<AgentRunStatus>().ToHashSet(), counts.ByStatus.Keys.ToHashSet());
            Assert.Equal(Enum.GetValues<AgentWaitReason>().ToHashSet(), counts.ByWaitReason.Keys.ToHashSet());
            foreach (var status in Enum.GetValues<AgentRunStatus>())
            {
                var expected = filter.Status is { } only && only != status
                    ? new AgentRunCount(0, AtLeast: false)
                    : await host.Monitor.CountRunsAsync(filter with { Status = status });
                Assert.Equal(expected, counts.ByStatus[status]);
            }
            foreach (var reason in Enum.GetValues<AgentWaitReason>())
            {
                Assert.Equal(await host.Monitor.CountRunsAsync(filter with { WaitReason = reason }), counts.ByWaitReason[reason]);
            }
        }
        var every = await host.Monitor.CountRunsByStatusAsync();
        Assert.Equal(new AgentRunCount(runs.Count, AtLeast: false), every.All);
        Assert.Equal(new AgentRunCount(6, AtLeast: false), every.NeedsAttention);
        Assert.Equal(new AgentRunCount(2, AtLeast: false), every.ByWaitReason[AgentWaitReason.Paused]);
    }

    [Fact]
    public async Task TheCountsByStatus_OfMoreRunsThanTheyRead_SayEveryCountIsAtLeast()
    {
        RunSummaryGroupCount[] groups =
        [
            new((int)AgentRunStatus.Completed, null, false, 89_999),
            new((int)AgentRunStatus.Waiting, (int)AgentWaitReason.Approval, true, 10_001),
        ];

        var read = AgentRunSummaries.Counts(groups, AgentMonitor.MaxCount, AgentMonitor.MaxRunsCountedByStatus);
        var cut = AgentRunSummaries.Counts([.. groups, new((int)AgentRunStatus.Failed, null, true, 1)], AgentMonitor.MaxCount, AgentMonitor.MaxRunsCountedByStatus);

        Assert.Equal(
            (new AgentRunCount(AgentMonitor.MaxCount, true), new AgentRunCount(AgentMonitor.MaxCount, true), new AgentRunCount(0, false), new AgentRunCount(0, false)),
            (read.All, read.ByStatus[AgentRunStatus.Completed], read.ByStatus[AgentRunStatus.Failed], read.ByWaitReason[AgentWaitReason.Signal]));
        Assert.Equal(new AgentRunCount(AgentMonitor.MaxCount, true), read.NeedsAttention);
        Assert.Equal(
            (new AgentRunCount(1, true), new AgentRunCount(0, true), new AgentRunCount(AgentMonitor.MaxCount, true)),
            (cut.ByStatus[AgentRunStatus.Failed], cut.ByWaitReason[AgentWaitReason.Signal], cut.All));
    }

    [Fact]
    public async Task TheCountsByStatus_OfAStoreWithMoreMatchingRunsThanTheMonitorReads_SayEveryCountIsAtLeast()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var everyRowItReads = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { GroupsOf = limit => [new((int)AgentRunStatus.Completed, null, false, limit)] };
        var exactlyTheMost = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            GroupsOf = _ => [new((int)AgentRunStatus.Completed, null, false, AgentMonitor.MaxRunsCountedByStatus)],
        };

        var cut = await host.MonitorOver(everyRowItReads).CountRunsByStatusAsync();
        var whole = await host.MonitorOver(exactlyTheMost).CountRunsByStatusAsync();

        Assert.Equal(
            (new AgentRunCount(AgentMonitor.MaxCount, true), new AgentRunCount(0, true), new AgentRunCount(0, true)),
            (cut.All, cut.ByStatus[AgentRunStatus.Failed], cut.NeedsAttention));
        Assert.Equal(
            (new AgentRunCount(AgentMonitor.MaxCount, true), new AgentRunCount(0, false), new AgentRunCount(0, false)),
            (whole.All, whole.ByStatus[AgentRunStatus.Failed], whole.NeedsAttention));
    }

    [Fact]
    public async Task EachFilter_ListsAndCountsExactlyTheRunsThatMatchIt()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait", Depth: 1), With(("tenant", "acme"), ("region", "eu")));
        var acme = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"), With(("tenant", "acme")));
        var globex = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"), With(("tenant", "globex")));
        var acmeUs = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"), With(("tenant", "acme"), ("region", "us")));
        var waiting = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, With(("tenant", "acme"), ("region", "eu")));
        await host.DrainAsync();
        var ward = (await host.Agents.GetRunAsync(guardian))!.Wait!.ChildRunId!.Value;
        var grandWard = (await host.Agents.GetRunAsync(ward))!.Wait!.ChildRunId!.Value;
        await host.RefreshAsync();

        var cases = new (AgentRunFilter Filter, Guid[] Runs)[]
        {
            (new AgentRunFilter(), [guardian, ward, grandWard, acme, globex, acmeUs, waiting]),
            (new AgentRunFilter { Agent = "route" }, [acme, globex, acmeUs]),
            (new AgentRunFilter { Agent = "Route" }, []),
            (new AgentRunFilter { Agent = "ward" }, [ward, grandWard]),
            (new AgentRunFilter { Status = AgentRunStatus.Completed }, [acme, globex, acmeUs]),
            (new AgentRunFilter { Status = AgentRunStatus.Waiting }, [guardian, ward, grandWard, waiting]),
            (new AgentRunFilter { WaitReason = AgentWaitReason.Signal }, [grandWard, waiting]),
            (new AgentRunFilter { WaitReason = AgentWaitReason.Child }, [guardian, ward]),
            (new AgentRunFilter { ParentRunId = guardian }, [ward]),
            (new AgentRunFilter { ParentRunId = ward }, [grandWard]),
            (new AgentRunFilter { Attributes = ScopeAttributes.Empty.With("tenant", "acme") }, [guardian, ward, grandWard, acme, acmeUs, waiting]),
            (new AgentRunFilter { Attributes = ScopeAttributes.Empty.With("tenant", "acme").With("region", "eu") }, [guardian, ward, grandWard, waiting]),
            (new AgentRunFilter { Agent = "route", Attributes = ScopeAttributes.Empty.With("tenant", "acme") }, [acme, acmeUs]),
        };
        foreach (var (filter, expected) in cases)
        {
            Assert.Equal(expected.ToHashSet(), (await ListAllAsync(host, filter)).Select(run => run.RunId).ToHashSet());
            Assert.Equal(new AgentRunCount(expected.Length, AtLeast: false), await host.Monitor.CountRunsAsync(filter));
        }
        Assert.Equal(guardian, (await RowAsync(host, ward)).ParentRunId);
        Assert.Null((await RowAsync(host, guardian)).ParentRunId);
    }

    [Fact]
    public async Task ThePagesOfTheList_HoldEveryRunOnce_NewestFirst_AndTheLastHasNoNext()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var started = new List<Guid>();
        for (var i = 0; i < 120; i++)
        {
            if (i % 10 == 0)
            {
                await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
            }
            started.Add(await host.Agents.StartAsync<BigAgent, BigState>(new BigState("")));
        }

        var pages = new List<AgentRunPage>();
        AgentRunCursor? after = null;
        do
        {
            var page = await host.Monitor.ListRunsAsync(new AgentRunListQuery { After = after, Limit = 50 });
            pages.Add(page);
            after = page.Next;
        }
        while (after is not null);

        Assert.Equal([50, 50, 20], pages.Select(page => page.Runs.Count));
        Assert.Null(pages[^1].Next);
        var listed = pages.SelectMany(page => page.Runs).ToList();
        Assert.Equal(started.ToHashSet(), listed.Select(run => run.RunId).ToHashSet());
        Assert.Equal(120, listed.Select(run => run.RunId).Distinct().Count());
        Assert.Equal(listed.Select(run => run.StartedAt).OrderDescending(), listed.Select(run => run.StartedAt));
        Assert.Equal((await ListAllAsync(host)).Select(run => run.RunId), listed.Select(run => run.RunId));
        Assert.Null((await host.Monitor.ListRunsAsync(new AgentRunListQuery { After = pages[0].Next, Limit = 70 })).Next);
        Assert.NotNull((await host.Monitor.ListRunsAsync(new AgentRunListQuery { After = pages[0].Next, Limit = 69 })).Next);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = host.Harness.Store.Bounds.MaxMonitorPageSize + 1 }));
    }

    [Fact]
    public async Task APageOfTheStoresLargestSize_HasANextOnlyWhenARunThatMatchesComesAfterIt()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var max = host.Harness.Store.Bounds.MaxMonitorPageSize;
        var oldest = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        for (var i = 0; i < max; i++)
        {
            await host.Agents.StartAsync<BigAgent, BigState>(new BigState(""));
        }

        var bigOnly = await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = new AgentRunFilter { Agent = "big" }, Limit = max });
        var every = await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = max });
        var rest = await host.Monitor.ListRunsAsync(new AgentRunListQuery { After = every.Next, Limit = max });
        var afterTheNewest = new AgentRunCursor(every.Runs[0].StartedAt, every.Runs[0].RunId);
        var fullLast = await host.Monitor.ListRunsAsync(new AgentRunListQuery { After = afterTheNewest, Limit = max });

        Assert.Equal((max, (AgentRunCursor?)null), (bigOnly.Runs.Count, bigOnly.Next));
        Assert.Equal(max, every.Runs.Count);
        Assert.NotNull(every.Next);
        Assert.Equal(oldest, Assert.Single(rest.Runs).RunId);
        Assert.Null(rest.Next);
        Assert.Equal((max, oldest, (AgentRunCursor?)null), (fullLast.Runs.Count, fullLast.Runs[^1].RunId, fullLast.Next));
    }

    [Fact]
    public async Task AFilterWhoseAgentHoldsNul_IsRejected_ByTheListAndTheCount()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var filter = new AgentRunFilter { Agent = "route\0" };

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = filter }));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Monitor.CountRunsAsync(filter));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Monitor.CountRunsByStatusAsync(filter));
    }

    [Fact]
    public async Task AQueryWithANullFilter_ListsEveryRun_AndTheGateSeesTheDefaultFilter()
    {
        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(gates: g => g.AuthorizeViewRuns = (request, _) =>
        {
            asked.Add(request);
            return ValueTask.FromResult(true);
        });
        var runId = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));

        var page = await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = null! });

        Assert.Equal(runId, Assert.Single(page.Runs).RunId);
        Assert.Equal([new AgentOperatorRequest.ListRuns(new AgentRunFilter())], asked);
    }

    [Fact]
    public async Task ACountOfMoreRunsThanItsCap_StopsAtTheCap_AndSaysSo()
    {
        var host = new AgentTestHost(gates: AllowAll);
        for (var i = 0; i < AgentMonitor.MaxCount; i++)
        {
            await host.Agents.StartAsync<BigAgent, BigState>(new BigState(""));
        }

        Assert.Equal(new AgentRunCount(AgentMonitor.MaxCount, AtLeast: false), await host.Monitor.CountRunsAsync());
        await host.Agents.StartAsync<BigAgent, BigState>(new BigState(""));
        Assert.Equal(new AgentRunCount(AgentMonitor.MaxCount, AtLeast: true), await host.Monitor.CountRunsAsync());
        var counts = await host.Monitor.CountRunsByStatusAsync();
        Assert.Equal(new AgentRunCount(AgentMonitor.MaxCount, AtLeast: true), counts.All);
        Assert.Equal(new AgentRunCount(AgentMonitor.MaxCount, AtLeast: true), counts.ByStatus[AgentRunStatus.Running]);
        Assert.Equal(new AgentRunCount(0, AtLeast: false), counts.ByStatus[AgentRunStatus.Failed]);
        Assert.Equal(new AgentRunCount(0, AtLeast: false), await host.Monitor.CountRunsAsync(new AgentRunFilter { Agent = "route" }));
    }

    [Fact]
    public async Task ASignalAnApprovalARerunAndALift_EachShowAfterOnePass_WithNoSlotOfTheRunCommitting()
    {
        var host = new AgentTestHost(maxAttempts: 1, gates: AllowAll, governance: ApprovedSpending);
        var signalled = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        var approved = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        var rerun = await host.Agents.StartAsync<SlowSleeperAgent, RouteState>(new RouteState("start"));
        var lifted = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));
        await host.RefreshAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(lifted)));
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, signalled)).Wait!.Reason);
        Assert.Equal(AgentWaitReason.Approval, (await RowAsync(host, approved)).Wait!.Reason);
        Assert.Equal(AgentRunStatus.Failed, (await RowAsync(host, rerun)).Status);
        Assert.Equal(AgentWaitReason.Quarantined, (await RowAsync(host, lifted)).Wait!.Reason);

        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(signalled, new Approve(true, "alice"), "a"));
        var approval = (await host.Agents.GetRunAsync(approved))!.Wait!.Approval!;
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(approved, approval.ActionHash, "bob"));
        var wake = Assert.Single(await host.SlotsAsync(rerun), slot => slot.State == JobState.DeadLettered).JobId;
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(wake, "alice", "the wake failed")).Outcome);
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "alice"));
        await host.RefreshAsync();

        foreach (var runId in new[] { signalled, approved, rerun })
        {
            Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);
            var row = await RowAsync(host, runId);
            Assert.Equal((AgentRunStatus.Running, (AgentRunWait?)null), (row.Status, row.Wait));
        }
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(lifted))!.Wait!.Reason);
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, lifted)).Wait!.Reason);
    }

    [Fact]
    public async Task BothReads_AskTheViewRunsGateWithTheFilter_AndThrowWhenItDeniesOrIsUnset()
    {
        var unset = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await unset.Monitor.ListRunsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await unset.Monitor.CountRunsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await unset.Monitor.CountRunsByStatusAsync());

        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(gates: g => g.AuthorizeViewRuns = (request, _) =>
        {
            asked.Add(request);
            return ValueTask.FromResult(request is AgentOperatorRequest.ListRuns { Filter.Agent: "route" });
        });
        var routes = new AgentRunFilter { Agent = "route" };
        var others = new AgentRunFilter { Agent = "big" };

        Assert.Empty((await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = routes })).Runs);
        Assert.Equal(new AgentRunCount(0, AtLeast: false), await host.Monitor.CountRunsAsync(routes));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = others }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Monitor.CountRunsAsync(others));
        Assert.Equal(new AgentRunCount(0, AtLeast: false), (await host.Monitor.CountRunsByStatusAsync(routes)).All);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Monitor.CountRunsByStatusAsync(others));
        Assert.Equal(
            [
                new AgentOperatorRequest.ListRuns(routes), new AgentOperatorRequest.ListRuns(routes), new AgentOperatorRequest.ListRuns(others),
                new AgentOperatorRequest.ListRuns(others), new AgentOperatorRequest.ListRuns(routes), new AgentOperatorRequest.ListRuns(others),
            ],
            asked);
    }

    [Fact]
    public async Task AChangeASecondAfterARefresh_ShowsAtThePassFourSecondsAfterTheRefreshNotTwo_AndAChangeAfterAQuietSpellAtTheNextPass()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.RefreshAsync();
        var refreshed = host.Harness.Now;
        async Task<AgentRunSummary> PassAtAsync(int second)
        {
            await host.Harness.AdvanceAsync(refreshed.AddSeconds(second) - host.Harness.Now);
            await host.RefreshAsync();
            return await RowAsync(host, runId);
        }

        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        var early = await PassAtAsync(2);
        Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal((AgentWaitReason.Signal, refreshed), (early.Wait!.Reason, early.RefreshedAt));
        var shown = await PassAtAsync(4);
        Assert.Equal((AgentWaitReason.Quarantined, refreshed.AddSeconds(4)), (shown.Wait!.Reason, shown.RefreshedAt));

        foreach (var second in new[] { 6, 8, 10 })
        {
            Assert.Equal(refreshed.AddSeconds(4), (await PassAtAsync(second)).RefreshedAt);
        }
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "alice"));
        var next = await PassAtAsync(12);
        Assert.Equal((AgentWaitReason.Signal, refreshed.AddSeconds(12)), (next.Wait!.Reason, next.RefreshedAt));
    }

    [Fact]
    public async Task InAnAppsHarness_AdvanceAndRunDue_EachEndWithAPass_SoTheListAndTheCountShowHowARunEnded()
    {
        var services = new ServiceCollection().AddSingleton<NodeLog>();
        services.UseAgents(agents =>
        {
            agents.Controls.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
            agents.Add<RouteAgent>(o => o.Json(AgentTestJson.Default)).Add<ApproverAgent>(o => o.Json(AgentTestJson.Default));
        });
        var provider = services.BuildServiceProvider();
        var harness = new BackWaveHarness(new JobRegistry(provider.GetServices<JobRegistration>()), provider);
        var agents = harness.Client.Agents(provider);
        var monitor = harness.Monitor.Agents(provider);
        var route = await agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        var approval = await agents.StartAsync<ApproverAgent, ApprovalState>(Forever);

        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        var runs = (await monitor.ListRunsAsync()).Runs.ToDictionary(run => run.RunId);
        Assert.Equal((AgentRunStatus.Completed, harness.Now), (runs[route].Status, runs[route].RefreshedAt));
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (runs[approval].Status, runs[approval].Wait!.Reason));
        Assert.Equal(new AgentRunCount(1, AtLeast: false), await monitor.CountRunsAsync(new AgentRunFilter { Status = AgentRunStatus.Completed }));

        await harness.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(AgentSignalResult.Posted, await agents.SignalAsync(approval, new Approve(true, "alice"), "a"));
        await harness.RunDueAsync();

        var answered = Assert.Single((await monitor.ListRunsAsync(new AgentRunListQuery { Filter = new AgentRunFilter { Agent = "approver" } })).Runs);
        Assert.Equal((AgentRunStatus.Completed, harness.Now), (answered.Status, answered.RefreshedAt));
        Assert.Equal(new AgentRunCount(2, AtLeast: false), await monitor.CountRunsAsync(new AgentRunFilter { Status = AgentRunStatus.Completed }));
    }

    [Fact]
    public async Task OnAHost_ARunTheListShowedRunningWhileItsNodeWorked_ListsCompletedSecondsAfterItEnds()
    {
        var latch = new NodeLatch();
        var store = new InMemoryJobStore();
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton(latch)
                .AddBackWave(backwave => backwave
                    .UseStore(store)
                    .AddWorkerGroup(new WorkerGroupOptions
                    {
                        Name = "agents",
                        Policy = new DispatchPolicy.Strict(["default"]),
                        PollInterval = TimeSpan.FromMilliseconds(25),
                    }))
                .UseAgents(agents =>
                {
                    agents.Controls.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
                    agents.Add<LatchedAgent>(o => o.Json(AgentTestJson.Default));
                }))
            .Build();
        await host.StartAsync();
        var agents = host.Services.GetRequiredService<IAgentClient>();
        var monitor = host.Services.GetRequiredService<AgentMonitor>();

        var runId = await agents.StartAsync<LatchedAgent, RouteState>(new RouteState("start"));
        await latch.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var working = TimeProvider.System.GetUtcNow();
        await store.MarkRunsDirtyAsync([runId]);
        var whileWorking = await RowOnceAsync(row => row.RefreshedAt > working
            && store.PeekDirtyRunSummaries(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = 1 }).Count == 0);
        latch.Release.SetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = await agents.WaitAsync(runId, TimeSpan.FromMilliseconds(25), timeout.Token);
        var afterEnd = await RowOnceAsync(row => row.Status == AgentRunStatus.Completed);
        await host.StopAsync();

        Assert.Equal(AgentRunStatus.Running, whileWorking.Status);
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(AgentRunStatus.Completed, afterEnd.Status);

        async Task<AgentRunSummary> RowOnceAsync(Func<AgentRunSummary, bool> shows)
        {
            var deadline = TimeProvider.System.GetUtcNow() + TimeSpan.FromSeconds(20);
            while (true)
            {
                var row = Assert.Single((await monitor.ListRunsAsync()).Runs, listed => listed.RunId == runId);
                if (shows(row))
                {
                    return row;
                }
                Assert.True(TimeProvider.System.GetUtcNow() <= deadline, $"After 20 s the list still showed {row}.");
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    [Fact]
    public async Task AChangeNotedWhileTheHostStops_ReachesTheStore_SoTheNextPassOfAnyHostShowsIt()
    {
        var store = new InMemoryJobStore();
        var clock = new ManualClock { Now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var runId = Guid.Empty;
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton<IJobStore>(store)
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton<IHostedService>(sp => new WhenStopped(() => sp.GetRequiredService<AgentCatalog>().Marks.MarkIfRoom(runId)))
                .UseAgents(agents =>
                {
                    agents.Controls.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
                    agents.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
                }))
            .Build();
        var agentsClient = new BackWaveClient(store, new JobRegistry(host.Services.GetServices<JobRegistration>()), clock).Agents(host.Services);
        var monitor = new BackWaveMonitor(store).Agents(host.Services);
        var otherCatalog = new ServiceCollection().UseAgents(agents => agents.Add<BigAgent>(o => o.Json(AgentTestJson.Default)))
            .BuildServiceProvider().GetRequiredService<AgentCatalog>();
        var otherHost = new AgentRunSummaryRefresher(store, otherCatalog, clock, NullLogger.Instance);
        runId = await agentsClient.StartAsync<BigAgent, BigState>(new BigState(""));
        clock.Advance(AgentTestHost.RefreshGap);
        await otherHost.PassAsync(CancellationToken.None);
        Assert.Equal(clock.Now, Assert.Single((await monitor.ListRunsAsync()).Runs).RefreshedAt);

        await host.StartAsync();
        await host.StopAsync();
        clock.Advance(AgentTestHost.RefreshGap);
        await otherHost.PassAsync(CancellationToken.None);

        Assert.Equal(clock.Now, Assert.Single((await monitor.ListRunsAsync()).Runs).RefreshedAt);
    }

    /// <summary>
    /// Notes a change while the host stops it, as a worker group does when it writes its last outcomes. The host stops
    /// its services in the reverse of their order, so one added before <c>UseAgents</c>, as <c>AddBackWave</c> adds its
    /// worker groups, stops after the refresher's loop has ended.
    /// </summary>
    private sealed class WhenStopped(Action note) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            note();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ARunWhoseDelayEnded_ListsRunning_OnceASlotOfItStarts_BeforeTheSlotEnds()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.Harness.RunDueAsync();
        var due = (await host.Agents.GetRunAsync(runId))!.Wait!.Until!.Value;
        await host.Harness.AdvanceAsync(due - TimeSpan.FromMinutes(1) - host.Harness.Now);
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Delay, (await RowAsync(host, runId)).Wait!.Reason);

        await host.RunAttemptWithoutOutcomeAsync("w1", clock: new ManualClock { Now = due }, claimAt: due);
        var afterDue = new AgentRunSummaryRefresher(
            host.Harness.Store, host.Services.GetRequiredService<AgentCatalog>(), new ManualClock { Now = due + TimeSpan.FromSeconds(1) }, NullLogger.Instance);
        await afterDue.PassAsync(CancellationToken.None);

        Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);
        var row = await RowAsync(host, runId);
        Assert.Equal((AgentRunStatus.Running, (AgentRunWait?)null), (row.Status, row.Wait));
    }

    [Theory]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    public async Task AHoldOfAnAgent_ListsTheWaitingChildOfItsRunHeld_ThoughTheChildRunsAnotherAgent_AndItsLiftListsItWaitingAgain(
        ControlVerb verb, AgentWaitReason held)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();
        var parent = (await host.Agents.GetRunAsync(runId))!;
        var child = parent.Wait!.ChildRunId!.Value;
        await host.RefreshAsync();
        Assert.Equal(("ward", AgentWaitReason.Signal), ((await RowAsync(host, child)).Agent, (await RowAsync(host, child)).Wait!.Reason));

        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Definition(parent.Agent)));
        await host.RefreshAsync();

        Assert.Equal(held, (await host.Agents.GetRunAsync(child))!.Wait!.Reason);
        Assert.Equal(held, (await RowAsync(host, child)).Wait!.Reason);

        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        Assert.Equal(
            ControlLiftResult.Lifted,
            verb == ControlVerb.Quarantine
                ? await host.Operator.ReleaseQuarantineAsync(control.ControlId, "bob")
                : await host.Operator.LiftControlAsync(control.ControlId, "bob"));
        await host.RefreshAsync();

        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(child))!.Wait!.Reason);
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, child)).Wait!.Reason);
    }

    [Fact]
    public async Task ACancelOfARun_ListsItsChildCancelled_AlsoWhenTheChildsFirstSegmentWasPurged()
    {
        var host = new AgentTestHost(gates: AllowAll, agentOptions: (_, options) => options.Limits(limits => limits.NodesPerSegment = 1));
        var runId = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();
        var child = (await host.Agents.GetRunAsync(runId))!.Wait!.ChildRunId!.Value;
        Assert.True(await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 1_000) > 0);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(child));
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, child)).Wait!.Reason);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(child))!.Status);
        Assert.Equal(AgentRunStatus.Cancelled, (await RowAsync(host, child)).Status);
    }

    [Fact]
    public async Task AnOutcomeAppliedWithoutItsMark_LeavesTheRowStaleUntilTheStaleWindow_AndOnePassAfterItConverges()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<BigAgent, BigState>(new BigState(""));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Running, (await RowAsync(host, runId)).Status);

        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Harness.AdvanceAsync(AgentRunSummaryRefresher.StaleAfter - TimeSpan.FromSeconds(1));
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Running, (await RowAsync(host, runId)).Status);

        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(2));
        await host.RefreshAsync();
        var row = await RowAsync(host, runId);
        Assert.Equal((AgentRunStatus.Completed, 1, host.Harness.Now), (row.Status, row.NodeExecutions, row.RefreshedAt));
    }

    [Fact]
    public async Task ARunThatWaitsWithNoDueTime_IsNotReadAgainAfterTheStaleWindow_AndAMarkStillShowsItsChange()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, runId)).Wait!.Reason);

        await host.Harness.AdvanceAsync(AgentRunSummaryRefresher.StaleAfter + TimeSpan.FromMinutes(1));
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);
        await host.RefresherOver(counting).PassAsync(CancellationToken.None);
        Assert.Equal((0, 0), (counting.ReadRunMembersCalls, counting.ReadMembersCalls));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a"));
        await host.DrainAsync();
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
    }

    [Fact]
    public async Task ARunThatEndsWithItsMarksLost_WhileItsRowShowsAWaitWithNoDueTime_ListsCompletedAfterTheReconcile()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, runId)).Wait!.Reason);

        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a"));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        await host.RefresherOver(new AgentHoldTests.HookedHoldStore(host.Harness.Store) { DropsMarks = true }).FlushMarksAsync(CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Harness.AdvanceAsync(AgentRunSummaryRefresher.StaleAfter + TimeSpan.FromMinutes(1));
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, runId)).Wait!.Reason);

        Assert.Equal(1, await AgentCleanup.ReconcileRunSummariesAsync(host.Harness.Store, host.Harness.Client.Clock, CancellationToken.None));
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
    }

    [Fact]
    public async Task ASlotThatEndsAfterARefreshReadItsRun_WithItsMarksLost_IsFoundByTheHourlyReconcile()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "a"));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store);
        store.AfterReadMembers = async () =>
        {
            store.AfterReadMembers = null;
            await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
            await host.RefresherOver(new AgentHoldTests.HookedHoldStore(host.Harness.Store) { DropsMarks = true }).FlushMarksAsync(CancellationToken.None);
        };

        await host.RefresherOver(store).PassAsync(CancellationToken.None);
        Assert.Equal(AgentRunStatus.Running, (await RowAsync(host, runId)).Status);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);

        Assert.Equal(1, await AgentCleanup.ReconcileRunSummariesAsync(host.Harness.Store, host.Harness.Client.Clock, CancellationToken.None));
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
    }

    [Fact]
    public async Task TheHourlyReconcile_Ends_WhileTheRefresherReadsEveryRunItMarksAndASlotOfEachEndsAgain()
    {
        var clock = new ManualClock { Now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var slotsEnded = clock.GetUtcNow().AddSeconds(-1);
        var calls = 0;
        var store = new AgentHoldTests.HookedHoldStore(new InMemoryJobStore())
        {
            Reconcile = (limit, endedBefore) =>
            {
                Assert.True(++calls <= 3, "The reconcile marked the same runs again after each refresh.");
                var marked = slotsEnded < endedBefore ? limit : 0;
                clock.Advance(TimeSpan.FromSeconds(2));
                slotsEnded = clock.GetUtcNow().AddSeconds(-1);
                return new RunSummaryReconcileResult(0, 0, marked);
            },
        };

        Assert.Equal(AgentCleanup.ReconcilePage, await AgentCleanup.ReconcileRunSummariesAsync(store, clock, CancellationToken.None));
    }

    [Theory]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    public async Task AHoldAppliedWhileNoHostRan_ListsTheWaitingRunHeld_AfterTheFirstPassOfAHost(ControlVerb verb, AgentWaitReason held)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, runId)).Wait!.Reason);

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefresherOver(host.Harness.Store).PassAsync(CancellationToken.None);

        Assert.Equal(held, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal(held, (await RowAsync(host, runId)).Wait!.Reason);
    }

    [Fact]
    public async Task AHostsFirstPass_ReadsARunAHoldMayHaveChangedWhileNoHostRan_AfterARunAMarkNames()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var held = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.RefreshAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var marked = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.RefreshAsync();

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(held)));
        await host.Harness.Store.MarkRunsDirtyAsync([marked]);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        List<Guid> claimed = [];
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AfterClaim = (_, rows) =>
            {
                claimed.AddRange(rows.Select(row => row.RunId));
                return ValueTask.CompletedTask;
            },
        };
        await host.RefresherOver(store).PassAsync(CancellationToken.None);

        Assert.Equal([marked, held], claimed);
        Assert.Equal(AgentWaitReason.Paused, (await RowAsync(host, held)).Wait!.Reason);
    }

    [Theory]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    public async Task AHoldLiftedWhileNoHostRan_ListsTheWaitingRunAsItWaits_AfterTheFirstPassOfAHost(ControlVerb verb, AgentWaitReason held)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var hold = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        Assert.Equal(held, (await RowAsync(host, runId)).Wait!.Reason);

        Assert.Equal(ControlLiftResult.Lifted, verb == ControlVerb.Quarantine
            ? await host.Operator.ReleaseQuarantineAsync(hold.ControlId, "bob")
            : await host.Operator.LiftControlAsync(hold.ControlId, "bob"));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefresherOver(host.Harness.Store).PassAsync(CancellationToken.None);

        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal(AgentWaitReason.Signal, (await RowAsync(host, runId)).Wait!.Reason);
    }

    [Fact]
    public async Task RowsWhoseRunIsGone_DoNotKeepAPassFromARunBehindThem_AndThePassDeletesThem()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var started = host.Harness.Now;
        var completed = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        var agent = (await RowAsync(host, completed)).Agent;
        var index = (IRunIndexStore)host.Harness.Store;
        for (var i = 0; i < 150; i++)
        {
            var orphan = Guid.NewGuid();
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                new WorkflowDefinition { WorkflowId = orphan, Members = [new NewJob(Guid.NewGuid(), "orphan", "{}"u8.ToArray(), "orphans", started.AddDays(1))] },
                started.AddMinutes(-1), new byte[StateBlobAddress.Length], "state"u8.ToArray(), [],
                summary: new RunSummaryValues { RunId = orphan, Segment = orphan, Agent = agent, Version = 1, Status = 0, StartedAt = started.AddMinutes(-1) }));
        }

        await host.RefreshAsync();

        var row = Assert.Single(await ListAllAsync(host));
        Assert.Equal((completed, AgentRunStatus.Completed), (row.RunId, row.Status));
    }

    [Fact]
    public async Task ARowWhoseRefreshAlwaysThrows_IsLoggedOnce_AndEachPassStillRefreshesTheOtherRuns()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var capture = new LogCapture();
        var refresher = new AgentRunSummaryRefresher(
            host.Harness.Store, host.Services.GetRequiredService<AgentCatalog>(), host.Harness.Client.Clock, new CapturingLogger(capture));
        var broken = Guid.NewGuid();
        var started = host.Harness.Now;
        Assert.Equal(WorkflowEnqueueResult.Ok, await ((IRunIndexStore)host.Harness.Store).StartRunAsync(
            new WorkflowDefinition { WorkflowId = broken, Members = [new NewJob(Guid.NewGuid(), AgentSlot.WireName, "{}"u8.ToArray(), "default", started.AddDays(1))] },
            started, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, broken.ToString("D"))],
            summary: new RunSummaryValues { RunId = broken, Segment = broken, Agent = "route", Version = 1, Status = 0, StartedAt = started }));

        var runs = new List<Guid>();
        for (var pass = 0; pass < 3; pass++)
        {
            runs.Add(await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")));
            await host.Harness.RunDueAsync();
            await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
            await refresher.PassAsync(CancellationToken.None);
        }

        var failed = Assert.Single(capture.Records, record => record.EventId == 3116);
        Assert.Contains(broken.ToString(), failed.Message);
        foreach (var runId in runs)
        {
            Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
        }
    }

    [Fact]
    public async Task ARefreshPass_ReadsTheRunsOfAPageInOneStoreRead()
    {
        var host = new AgentTestHost(gates: AllowAll);
        Guid[] runs = [
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")),
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")),
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")),
        ];
        await host.DrainAsync();
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        Assert.Equal(1, counting.ReadRunMembersCalls);
        foreach (var runId in runs)
        {
            Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
        }
    }

    [Fact]
    public async Task ARefreshOfARunItReadBefore_ReadsTheSameSlotsByIdForARunOf20TicksAndOneOf400()
    {
        var shortRun = await SlotsReadByTheSecondRefreshAsync(ticks: 20);
        var longRun = await SlotsReadByTheSecondRefreshAsync(ticks: 400);

        Assert.Equal(shortRun, longRun);
        Assert.Equal(0, longRun.Whole);
        Assert.InRange(longRun.ById, 1, 16);
    }

    [Fact]
    public async Task ARefreshOfARunItReadBefore_ThatRollsOverEvery7Nodes_ReadsAsFewSlotsByIdForARunOf400TicksAsOneOf20()
    {
        var shortRun = await SlotsReadByTheSecondRefreshAsync(ticks: 20, nodesPerSegment: 7);
        var longRun = await SlotsReadByTheSecondRefreshAsync(ticks: 400, nodesPerSegment: 7);

        Assert.Equal((0, 0), (shortRun.Whole, longRun.Whole));
        Assert.InRange(shortRun.ById, 1, 16);
        Assert.InRange(longRun.ById, 1, 16);
    }

    [Fact]
    public async Task ARefreshOfFiveRunsItReadBefore_ReadsThemByIdInTheRoundsOfOneRun_AndWritesThemInOneCall()
    {
        var oneRun = await ReadsOfTheSecondRefreshAsync(runs: 1);
        var fiveRuns = await ReadsOfTheSecondRefreshAsync(runs: 5);

        Assert.Equal((0, 1), (fiveRuns.ReadRunMembersCalls, fiveRuns.WriteCalls));
        Assert.Equal(oneRun.ReadMembersCalls, fiveRuns.ReadMembersCalls);
        Assert.Equal(5 * oneRun.MembersReadById, fiveRuns.MembersReadById);
    }

    private static async Task<AgentHoldTests.HookedHoldStore> ReadsOfTheSecondRefreshAsync(int runs)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runIds = new List<Guid>();
        for (var i = 0; i < runs; i++)
        {
            runIds.Add(await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 20)));
        }
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        await host.RefreshAsync();
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        foreach (var runId in runIds)
        {
            Assert.Equal(15, (await RowAsync(host, runId)).NodeExecutions);
        }
        return counting;
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("definition")]
    [InlineData("subject")]
    public async Task ARunThatCannotBeRefreshedById_IsLoggedAndLeftDirty_AndTheOtherRunsOfItsPageAreStillRefreshed(string corrupted)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runs = await FiveRefreshedRunsMarkedDirtyAsync(host);
        var broken = runs[2];
        var tooLong = new string('s', host.Harness.Store.Bounds.MaxGovernanceTextLength + 1);
        var corrupting = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            MapMember = member => member.Job.WorkflowId != broken ? member : member with
            {
                Job = member.Job with
                {
                    Payload = corrupted switch
                    {
                        "payload" => "{"u8.ToArray(),
                        "definition" => WithSeedValue(member.Job.Payload, "definition", null),
                        _ => WithSeedValue(member.Job.Payload, "subject", tooLong),
                    },
                },
            },
        };
        var capture = new LogCapture();

        await RefresherLoggingTo(host, corrupting, capture).PassAsync(CancellationToken.None);

        Assert.Equal([broken], DirtyRuns(host));
        Assert.Contains(broken.ToString(), Assert.Single(capture.Records, record => record.EventId == 3116).Message);
        Assert.Equal(0, corrupting.ReadRunMembersCalls);
    }

    [Theory]
    [InlineData(nameof(IAgentRunSummaryStore.ReadMembersAsync))]
    [InlineData(nameof(IAgentRunSummaryStore.ReadRunMembersAsync))]
    [InlineData(nameof(IAgentRunSummaryStore.WriteRunSummariesAsync))]
    public async Task AStoreCallOfAPageThatFailsForOneRun_FailsOnlyThatRun_AndTheOtherRunsOfThePageAreRefreshedAlone(string call)
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runs = await FiveRefreshedRunsMarkedDirtyAsync(host, refreshed: call != nameof(IAgentRunSummaryStore.ReadRunMembersAsync));
        var broken = runs[2];
        var failing = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { Fails = (call, broken) };
        var capture = new LogCapture();

        await RefresherLoggingTo(host, failing, capture).PassAsync(CancellationToken.None);

        Assert.Equal([broken], DirtyRuns(host));
        Assert.Contains(broken.ToString(), Assert.Single(capture.Records, record => record.EventId == 3116).Message);
        foreach (var runId in runs.Where(runId => runId != broken))
        {
            Assert.Equal(AgentRunStatus.Completed, (await RowAsync(host, runId)).Status);
        }
    }

    [Fact]
    public async Task ARefreshFromARerunWhoseOriginalSlotWasPurged_ReadsTheRunInFull()
    {
        var host = new AgentTestHost(maxAttempts: 1, gates: AllowAll);
        var runId = await host.Agents.StartAsync<SlowSleeperAgent, RouteState>(new RouteState("start"));
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));
        var wake = Assert.Single(await host.SlotsAsync(runId), slot => slot.State == JobState.DeadLettered).JobId;
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(wake, "alice", "the wake failed")).Outcome);
        await host.RefreshAsync();
        await host.Harness.Store.MarkRunsDirtyAsync([runId]);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var purging = new AgentHoldTests.HookedHoldStore(host.Harness.Store) { Purged = new HashSet<Guid> { wake } };
        var capture = new LogCapture();

        await RefresherLoggingTo(host, purging, capture).PassAsync(CancellationToken.None);

        Assert.Empty(DirtyRuns(host));
        Assert.DoesNotContain(capture.Records, record => record.EventId == 3116);
        Assert.Equal(1, purging.ReadRunMembersCalls);
        Assert.Equal((await host.Agents.GetRunAsync(runId))!.Status, (await RowAsync(host, runId)).Status);
    }

    [Fact]
    public async Task ARefreshAfterADeadLetterAndARerun_CountsTheNodeExecutionsTheRunHas()
    {
        var host = new AgentTestHost(maxAttempts: 1, gates: AllowAll);
        var runId = await host.Agents.StartAsync<SlowSleeperAgent, RouteState>(new RouteState("start"));
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));
        var wake = Assert.Single(await host.SlotsAsync(runId), slot => slot.State == JobState.DeadLettered).JobId;
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(wake, "alice", "the wake failed")).Outcome);
        await host.RefreshAsync();
        await host.Harness.Store.MarkRunsDirtyAsync([runId]);
        var beforeTheRerunRuns = new AgentRunSummaryRefresher(
            host.Harness.Store, host.Services.GetRequiredService<AgentCatalog>(), new FixedClock(host.Harness.Now + AgentTestHost.RefreshGap),
            NullLogger.Instance);

        await beforeTheRerunRuns.PassAsync(CancellationToken.None);

        Assert.Empty(DirtyRuns(host));
        var live = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(2, live.Totals.NodeExecutions);
        Assert.Equal(live.Totals.NodeExecutions, (await RowAsync(host, runId)).NodeExecutions);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ARowWhoseWalkStartIsASlotOfAnotherRun_IsReadInFull_AndLeavesTheOtherRunsRowAsItWas()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var (other, run) = (await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")),
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")));
        await host.DrainAsync();
        await host.RefreshAsync();
        var store = host.Harness.Store;
        await store.MarkRunsDirtyAsync([run]);
        var claimed = Assert.Single(store.PeekDirtyRunSummaries(
            new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = 10 }));
        var otherSlot = (await host.SlotsAsync(other))[0].JobId;
        var rows = await store.ListRunSummariesAsync(new() { Filter = new(), Limit = 10 });
        var row = rows.Single(listed => listed.Summary.RunId == run).Summary;
        Assert.Equal([true], await store.WriteRunSummariesAsync([new RunSummaryWrite(row, claimed.Version, null, otherSlot)], host.Harness.Now));
        await store.MarkRunsDirtyAsync([run]);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var counting = new AgentHoldTests.HookedHoldStore(store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        Assert.Empty(DirtyRuns(host));
        Assert.Equal(1, counting.ReadRunMembersCalls);
        var after = await store.ListRunSummariesAsync(new() { Filter = new(), Limit = 10 });
        Assert.Equal(rows.Single(listed => listed.Summary.RunId == other), after.Single(listed => listed.Summary.RunId == other));
        Assert.Equal(row, after.Single(listed => listed.Summary.RunId == run).Summary);
    }

    private static async Task<List<Guid>> FiveRefreshedRunsMarkedDirtyAsync(AgentTestHost host, bool refreshed = true)
    {
        var runs = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add(await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start")));
        }
        await host.DrainAsync();
        if (refreshed)
        {
            await host.RefreshAsync();
            await host.Harness.Store.MarkRunsDirtyAsync(runs);
        }
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        return runs;
    }

    private static AgentRunSummaryRefresher RefresherLoggingTo(AgentTestHost host, IJobStore store, LogCapture capture)
        => new(store, host.Services.GetRequiredService<AgentCatalog>(), host.Harness.Client.Clock, new CapturingLogger(capture));

    private static IEnumerable<Guid> DirtyRuns(AgentTestHost host)
        => host.Harness.Store.PeekDirtyRunSummaries(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = 100 })
            .Select(row => row.RunId);

    private static byte[] WithSeedValue(ReadOnlyMemory<byte> payload, string property, string? value)
    {
        var slot = JsonNode.Parse(payload.Span)!;
        slot[WorkflowInputEnvelope.InputKey]![property] = value;
        return Encoding.UTF8.GetBytes(slot.ToJsonString());
    }

    [Fact]
    public async Task ARefreshOfARunThatWentOnPastWhatItsReadRoundsReach_ReadsTheRunInFull()
    {
        const int Ticks = 7_000;
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, Ticks));
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Delay, (await RowAsync(host, runId)).Wait?.Reason);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(Ticks));
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        var row = await RowAsync(host, runId);
        Assert.Equal((AgentRunStatus.Completed, Ticks + 1), (row.Status, row.NodeExecutions));
        Assert.Equal(1, counting.ReadRunMembersCalls);
        Assert.True(
            counting.ReadMembersCalls >= AgentRunSummaryRefresher.MaxReadRounds,
            $"The refresh read by id in {counting.ReadMembersCalls} calls, fewer than its {AgentRunSummaryRefresher.MaxReadRounds} rounds.");
    }

    [Fact]
    public async Task ARefreshOfARunItReadBefore_OnAStoreThatReadsTwoIdsACall_ReadsTheSameSlotsById()
        => Assert.Equal(
            await SlotsReadByTheSecondRefreshAsync(ticks: 20),
            await SlotsReadByTheSecondRefreshAsync(ticks: 20, bounds: new StoreBounds { MaxMonitorPageSize = 2 }));

    private static async Task<(int Whole, int ById)> SlotsReadByTheSecondRefreshAsync(int ticks, int? nodesPerSegment = null, StoreBounds? bounds = null)
    {
        var host = new AgentTestHost(
            gates: AllowAll,
            bounds: bounds,
            agentOptions: nodesPerSegment is { } nodes ? (_, options) => options.Limits(limits => limits.NodesPerSegment = nodes) : null);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, ticks));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(ticks - 3));
        await host.RefreshAsync();
        Assert.Equal(AgentWaitReason.Delay, (await RowAsync(host, runId)).Wait?.Reason);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(4));
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        var row = await RowAsync(host, runId);
        Assert.Equal((AgentRunStatus.Completed, ticks + 1), (row.Status, row.NodeExecutions));
        return (counting.ReadRunMembersCalls, counting.MembersReadById);
    }

    [Fact]
    public async Task OnAStoreWhosePagesAreSmallerThanTheRefreshersPage_OnePassStillReadsSeveralPages()
    {
        const int StorePage = 10;
        var host = new AgentTestHost(gates: AllowAll, bounds: new StoreBounds { MaxMonitorPageSize = StorePage });
        for (var i = 0; i < 3 * StorePage; i++)
        {
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        }
        await host.DrainAsync();

        await host.RefreshAsync();

        Assert.Equal(new AgentRunCount(3 * StorePage, AtLeast: false), await host.Monitor.CountRunsAsync(new AgentRunFilter { Status = AgentRunStatus.Completed }));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ARefreshOfARunWithMoreSegmentsThanAStorePage_ReadsEverySegmentInOneStoreRead(int nodes)
    {
        const int PageSize = 2;
        var host = new AgentTestHost(
            gates: AllowAll, bounds: new StoreBounds { MaxMonitorPageSize = PageSize },
            agentOptions: (_, options) => options.Limits(limits => limits.NodesPerSegment = 1));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, nodes));
        await host.DrainAsync();
        var live = (await host.Agents.GetRunAsync(runId))!;
        var counting = new AgentHoldTests.HookedHoldStore(host.Harness.Store);

        await host.RefresherOver(counting).PassAsync(CancellationToken.None);

        var row = Assert.Single((await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = PageSize })).Runs);
        Assert.Equal((AgentRunStatus.Completed, nodes), (live.Status, live.Totals.NodeExecutions));
        Assert.True(live.Segments.Count > PageSize, $"The run has {live.Segments.Count} segments.");
        Assert.Equal((live.Status, live.Totals.NodeExecutions, live.EndedAt), (row.Status, row.NodeExecutions, row.EndedAt));
        Assert.Equal(1, counting.ReadRunMembersCalls);
    }

    [Fact]
    public void TheStoredStatusAndWaitCodes_NeverChange()
    {
        Assert.Equal(
            [(AgentRunStatus.Running, 0), (AgentRunStatus.Waiting, 1), (AgentRunStatus.Completed, 2), (AgentRunStatus.Failed, 3), (AgentRunStatus.Cancelled, 4), (AgentRunStatus.Drained, 5)],
            Enum.GetValues<AgentRunStatus>().Select(status => (status, (int)status)));
        Assert.Equal(
            [
                (AgentWaitReason.Delay, 0), (AgentWaitReason.Signal, 1), (AgentWaitReason.Paused, 2), (AgentWaitReason.Quarantined, 3), (AgentWaitReason.Approval, 4),
                (AgentWaitReason.BudgetExhausted, 5), (AgentWaitReason.Child, 6),
            ],
            Enum.GetValues<AgentWaitReason>().Select(reason => (reason, (int)reason)));
    }
}
