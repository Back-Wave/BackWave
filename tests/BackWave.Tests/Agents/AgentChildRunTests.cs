using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentChildRunTests
{
    private const string Cents = "cents";

    private static AgentStartOptions Acme => new() { Principal = "alice", Attributes = ScopeAttributes.Empty.With("tenant", "acme") };

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope, string? capability = null)
        => new() { Verb = verb, Scope = scope, Capability = capability, Actor = "alice", Reason = "incident" };

    private static async Task<IReadOnlyList<Guid>> DescendantsAsync(AgentTestHost host, Guid runId)
        => await host.Harness.Store.FindRunsAsync("$ancestor", runId.ToString("D"), null, 50);

    private static async Task<AgentRun> RunAsync(AgentTestHost host, Guid runId) => (await host.Agents.GetRunAsync(runId))!;

    private static string? OutcomeOf(AgentRun run) => run.State.Deserialize(ChildTestJson.Default.GuardianState)!.Outcome;

    /// <summary>Starts a guardian whose ward runs in <paramref name="mode"/>, runs everything due, and returns both runs' ids.</summary>
    private static async Task<(Guid Guardian, Guid Ward)> StartAsync(AgentTestHost host, string mode, int depth = 0)
    {
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState(mode, depth), Acme);
        await host.DrainAsync();
        var ward = (await RunAsync(host, guardian)).Wait?.ChildRunId ?? Assert.Single(await DescendantsAsync(host, guardian));
        return (guardian, ward);
    }

    [Fact]
    public async Task AChildRun_NamesTheRunThatStartedIt_AndARunAnAppStarted_NamesNone()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "wait", depth: 1);
        var below = (await RunAsync(host, ward)).Wait!.ChildRunId!.Value;

        Assert.Equal(
            ((Guid?)null, (Guid?)guardian, (Guid?)ward),
            ((await RunAsync(host, guardian)).ParentRunId, (await RunAsync(host, ward)).ParentRunId, (await RunAsync(host, below)).ParentRunId));
    }

    [Fact]
    public async Task AParentWaitsForItsChild_AndItsThenNodeReadsTheChildsFinalState()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(
            new GuardianState("wait", AddKey: "team", AddValue: "blue"), Acme);
        await host.DrainAsync();

        var waiting = await RunAsync(host, guardian);
        var ward = Assert.Single(await DescendantsAsync(host, guardian));
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Child, ward), (waiting.Status, waiting.Wait?.Reason, waiting.Wait?.ChildRunId));
        var child = await RunAsync(host, ward);
        Assert.Equal(("ward", AgentRunStatus.Waiting), (child.Agent, child.Status));
        Assert.Equal(ScopeAttributes.Empty.With("tenant", "acme").With("team", "blue"), child.Attributes);
        Assert.Equal([ward], await host.Harness.Store.FindRunsAsync("team", "blue", null, 10));

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await host.Agents.SignalAsync(guardian, new Approve(true, "mallory"), ChildReports.WaitKey(ward)));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go"));
        await host.Harness.RunDueAsync();

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.Equal("completed approved", OutcomeOf(done));
        Assert.Equal(["Start", "Merge"], done.History.Select(h => h.Node));
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, ward)).Status);
    }

    [Fact]
    public async Task AChildThatWouldChangeAnInheritedAttribute_FailsTheParent_BeforeAnyChildStarts()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(
            new GuardianState("complete", AddKey: "tenant", AddValue: "globex"), Acme);
        await host.DrainAsync();

        var failed = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Contains("'tenant'", failed.FailureReason, StringComparison.Ordinal);
        Assert.Empty(await DescendantsAsync(host, guardian));
        Assert.Equal([("Start", 1)], host.Log.Runs);
    }

    [Fact]
    public async Task AFailedChild_DoesNotFailItsParent_TheParentDecides()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "fail");

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.Equal("failed: the ward gave up", OutcomeOf(done));
        Assert.Equal(AgentRunStatus.Failed, (await RunAsync(host, ward)).Status);
    }

    [Fact]
    public async Task AChildWhoseNodeKeepsThrowing_ReachesItsParentAsFailed()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "throw");
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));

        var child = await RunAsync(host, ward);
        Assert.Equal(AgentRunStatus.Failed, child.Status);
        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("failed: Node 'Act' ended DeadLettered", OutcomeOf(done), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingARun_CancelsEveryDescendant_AlsoAWaitingOne()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, _) = await StartAsync(host, "wait", depth: 1);
        var descendants = await DescendantsAsync(host, guardian);
        Assert.Equal(2, descendants.Count);
        Assert.All(await Task.WhenAll(descendants.Select(d => RunAsync(host, d))), r => Assert.Equal(AgentRunStatus.Waiting, r.Status));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(guardian)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, guardian)).Status);
        foreach (var descendant in descendants)
        {
            Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, descendant)).Status);
        }
    }

    [Fact]
    public async Task CancellingAChildAlone_TheParentReadsCancelled_AndGoesOn()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await StartAsync(host, "wait");

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(ward)));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, ward)).Status);
        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("cancelled:", OutcomeOf(done), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADisableOfTheParent_HoldsTheChildAtItsNextNode_AndTheLiftResumesBoth()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await StartAsync(host, "wait");

        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(guardian)));
        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.DrainAsync();
        var held = await RunAsync(host, ward);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (held.Status, held.Wait?.Reason));

        await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, ward)).Status);
        Assert.Equal("completed approved", OutcomeOf(await RunAsync(host, guardian)));
    }

    [Fact]
    public async Task ARevokeAtTheRoot_DeniesEveryDescendantAtItsNextEffect()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, _) = await StartAsync(host, "wait-refund", depth: 1);
        var bystander = await host.Agents.StartAsync<WardAgent, WardState>(new WardState("wait-refund"));
        await host.DrainAsync();

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Run(guardian), "payments.refund"));
        foreach (var run in (await DescendantsAsync(host, guardian)).Append(bystander))
        {
            await host.Agents.SignalAsync(run, new Approve(true, "bob"), "go");
        }
        await host.DrainAsync();
        foreach (var run in await DescendantsAsync(host, guardian))
        {
            await host.Agents.SignalAsync(run, new Approve(true, "bob"), "go again");
        }
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, guardian)).Status);
        var notes = host.Log.Notes.Where(n => n.StartsWith("ward ", StringComparison.Ordinal) && n.Contains(": ", StringComparison.Ordinal)).ToList();
        Assert.Contains(notes, n => n.StartsWith("ward 1: denied:", StringComparison.Ordinal) && n.Contains("revoked", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("ward 0: denied:", StringComparison.Ordinal) && n.Contains("revoked", StringComparison.Ordinal));
        Assert.Contains("ward 0: refunded 40", notes);
        Assert.Equal(["ward-0-40"], host.Ledger.Refunds.Values.Select(r => r.OrderId));
    }

    [Fact]
    public async Task AChild_NeverUsesACapabilityItsParentDoesNotHave()
    {
        var host = new AgentTestHost();
        var (guardian, _) = await StartAsync(host, "mail");

        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, guardian)).Status);
        Assert.Contains(host.Log.Notes, n => n.StartsWith("ward 0: denied:", StringComparison.Ordinal) && n.Contains("'mail.send'", StringComparison.Ordinal));

        var alone = await host.Agents.StartAsync<WardAgent, WardState>(new WardState("mail"));
        await host.DrainAsync();
        Assert.Contains("ward 0: mailed", host.Log.Notes);
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, alone)).Status);
    }

    [Fact]
    public async Task ADefinitionDrain_StillLetsAnExistingRunStartAChild()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete"), Acme);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Definition("guardian")));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Definition("ward")));
        await host.DrainAsync();

        Assert.Equal("completed done", OutcomeOf(await RunAsync(host, guardian)));
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, Assert.Single(await DescendantsAsync(host, guardian)))).Status);
        await Assert.ThrowsAsync<AgentStartRefusedException>(
            async () => await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete"), Acme));
    }

    [Fact]
    public async Task AChildStartThatTheControlsRefuse_ReachesTheParentAsCancelled_AndStartsNothing()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete"), Acme);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Definition("ward")));
        await host.DrainAsync();

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("cancelled: The controls refused the child's start", OutcomeOf(done), StringComparison.Ordinal);
        Assert.Empty(await DescendantsAsync(host, guardian));
    }

    [Fact]
    public async Task AChildsSpend_ReducesItsParentsRunBudget()
    {
        var host = new AgentTestHost(
            governance: g =>
            {
                AgentTestHost.DefaultGovernance(g);
                g.Spend<IssueRefund, RefundReceipt>(Cents, e => (long)(e.Amount * 100), r => (long)(r.Amount * 100));
            },
            agentOptions: (type, options) =>
            {
                if (type == typeof(GuardianAgent))
                {
                    options.Budget(Cents, BudgetMode.Hard, 5_000);
                }
            });
        var (guardian, ward) = await StartAsync(host, "refund-twice");

        Assert.Equal(4_000, (await RunAsync(host, guardian)).Totals.Spend[Cents]);
        var held = await RunAsync(host, ward);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted), (held.Status, held.Wait?.Reason));
        Assert.Equal(["ward-0-40"], host.Ledger.Refunds.Values.Select(r => r.OrderId));
    }

    [Fact]
    public async Task AChildsReleaseOnItsParentsHardRunBudget_ResumesTheRunHeldOnIt()
    {
        var host = new AgentTestHost(
            governance: g =>
            {
                AgentTestHost.DefaultGovernance(g);
                g.Spend<IssueRefund, RefundReceipt>(Cents, e => (long)(e.Amount * 100), r => (long)(r.Amount * 100));
            },
            agentOptions: (type, options) =>
            {
                if (type == typeof(GuardianAgent))
                {
                    options.Budget(Cents, BudgetMode.Hard, 5_000);
                }
            });
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("refund"), Acme);
        AgentRun? whileReserved = null;
        host.Ledger.CreateFailuresLeft = 1;
        host.Ledger.BeforeCreate = () =>
        {
            host.Ledger.BeforeCreate = null;
            var ward = Assert.Single(DescendantsAsync(host, guardian).GetAwaiter().GetResult());
            var leased = host.SlotsAsync(ward).GetAwaiter().GetResult().Single(j => j.State == JobState.Leased);
            var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromMinutes(1);
            host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition()).AsTask().GetAwaiter().GetResult();
            var retryAt = host.Harness.Store.GetJobAsync(leased.JobId).AsTask().GetAwaiter().GetResult()!.DueTime;
            var watch = Assert.Single(host.Harness.Store.ClaimAsync(
                new ClaimRequest("watch-worker", ["default"], 1, AgentTestHost.LeaseDuration, retryAt)).AsTask().GetAwaiter().GetResult());
            Assert.Equal("agent-child-watch", watch.WireName);
            var retry = host.RunAttemptWithoutOutcomeAsync("retry-worker", new ManualClock { Now = retryAt }, claimAt: retryAt).GetAwaiter().GetResult();
            Assert.Equal(leased.JobId, retry.Job.JobId);
            Assert.Equal(OutcomeResult.Applied, host.Harness.Store.ReportOutcomeAsync(
                retry.Job.JobId, retry.WorkerId, retry.Job.Attempt, new JobOutcome.Success(), retryAt, output: retry.Output).AsTask().GetAwaiter().GetResult());
            whileReserved = RunAsync(host, ward).GetAwaiter().GetResult();
        };

        await host.DrainAsync();

        Assert.Equal(AgentWaitReason.BudgetExhausted, whileReserved!.Wait?.Reason);
        var done = await RunAsync(host, guardian);
        Assert.Equal((AgentRunStatus.Completed, "completed refunded 40"), (done.Status, OutcomeOf(done)));
        Assert.Equal(4_000, done.Totals.Spend[Cents]);
    }

    private static async Task<IReadOnlyList<JobRecord>> LiveWatchesAsync(AgentTestHost host)
        => [.. (await host.Harness.Store.ListJobsAsync(new JobQuery { WireName = "agent-child-watch" })).Where(j => !j.State.IsTerminal())];

    private static BackWaveOperator Raw(AgentTestHost host) => new(host.Harness.Store, host.Harness.Client.Clock);

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Disable)]
    public async Task AnExecutionControlOnTheParentsWaitingExecution_ReachesTheChild(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await StartAsync(host, "wait");
        var waiting = Assert.Single((await RunAsync(host, guardian)).Pending);
        Assert.Equal("Merge", waiting.Node);

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(waiting.ExecutionId)));
        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.DrainAsync();

        var child = await RunAsync(host, ward);
        if (verb == ControlVerb.Cancel)
        {
            Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, guardian)).Status);
            Assert.Equal(AgentRunStatus.Cancelled, child.Status);
        }
        else
        {
            Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (child.Status, child.Wait?.Reason));
        }
    }

    [Fact]
    public async Task AChildPurgedAfterItReported_StillReachesItsParent_WithItsFinalState()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait", FlakyMerge: true), Acme);
        await host.DrainAsync();
        var ward = Assert.Single(await DescendantsAsync(host, guardian));

        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.Harness.RunDueAsync();
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, ward)).Status);
        Assert.Contains(("Merge", 1), host.Log.Runs);
        await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 500);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(ward));
        await host.DrainAsync();

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.Equal("completed approved", OutcomeOf(done));
    }

    [Fact]
    public async Task AChildPurgedBeforeAnyReport_ReachesItsParentAsFailed_AndTheParentDecides()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "wait");

        await Raw(host).CancelWorkflowMembersAsync(ward, "ops", null, default);
        await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 500);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(ward));
        await host.DrainAsync();

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.Equal("failed: The child run was purged.", OutcomeOf(done));
        Assert.Empty(await LiveWatchesAsync(host));
    }

    [Fact]
    public async Task AChildWhoseAttemptsRunOut_ReachesItsParentWithinSeconds()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("throw"), Acme);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(20));

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("failed: Node 'Act' ended DeadLettered", OutcomeOf(done), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongRunningChildThatAnOperatorCancels_ReachesItsParentWithinFiveMinutes()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "wait");
        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(70));
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(host, guardian)).Status);

        await Raw(host).CancelWorkflowMembersAsync(ward, "ops", null, default);
        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("cancelled:", OutcomeOf(done), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChildCancelledWhileItsLastNodeReportsItsEnd_ListsThatNodeInItsHistory_AndReachesItsParent()
    {
        var host = new AgentTestHost(gates: AgentControlTests.ViewRuns);
        var (guardian, ward) = await StartAsync(host, "wait");
        await host.Agents.SignalAsync(ward, new Approve(true, "alice"), "approve-1");
        var cancelling = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundAppend = async append =>
            {
                await Raw(host).CancelWorkflowMembersAsync(ward, "ops", null, default);
                return await append();
            },
        };

        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1", store: cancelling);
        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "w1", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        await host.DrainAsync();

        var child = await RunAsync(host, ward);
        Assert.Equal(ward, attempt.Job.WorkflowId);
        Assert.Equal(AgentRunStatus.Cancelled, child.Status);
        Assert.Equal(3, child.Totals.NodeExecutions);
        Assert.Equal(["Start", "Act", "Act"], child.History.Select(e => e.Node));
        Assert.True(await AgentControlTests.EndedAfterItsNodeAsync(host, ward));
        Assert.StartsWith("cancelled:", OutcomeOf(await RunAsync(host, guardian)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChildCancelledWhileItsNodeRuns_ReachesItsParentWithinSeconds()
    {
        AgentTestHost host = null!;
        var cancelled = false;
        host = new AgentTestHost(governance: g =>
        {
            AgentTestHost.DefaultGovernance(g);
            g.Policy<IssueRefund>("cancel-while-running", r =>
            {
                if (!cancelled)
                {
                    cancelled = true;
                    Raw(host).CancelWorkflowMembersAsync(r.RunId, "ops", null, default).AsTask().GetAwaiter().GetResult();
                }
                return PolicyDecision.Allow;
            });
        });
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("refund"), Acme);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(15));

        Assert.True(cancelled);
        var done = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Completed, done.Status);
        Assert.StartsWith("cancelled:", OutcomeOf(done), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWatch_StopsOnceTheParentHasEnded_EvenWhileTheChildRuns()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "wait");
        Assert.NotEmpty(await LiveWatchesAsync(host));

        await Raw(host).CancelWorkflowMembersAsync(guardian, "ops", null, default);
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(3));

        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(host, ward)).Status);
        Assert.Empty(await LiveWatchesAsync(host));
    }

    [Fact]
    public async Task TheWatch_StopsOnceTheParentHasTheReport_WhileTheParentGoesOn()
    {
        var host = new AgentTestHost();
        var (guardian, _) = await StartAsync(host, "wait", depth: 1);
        var parent = (await RunAsync(host, guardian)).Wait!.ChildRunId!.Value;
        var child = (await RunAsync(host, parent)).Wait!.ChildRunId!.Value;

        await host.Agents.SignalAsync(child, new Approve(true, "bob"), "go");
        await host.Harness.AdvanceAsync(TimeSpan.FromHours(2));

        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, child)).Status);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), ((await RunAsync(host, parent)).Status, (await RunAsync(host, parent)).Wait?.Reason));
        var watch = Assert.Single(await LiveWatchesAsync(host));
        Assert.Equal(parent, JsonDocument.Parse(watch.Payload).RootElement.GetProperty("child").GetGuid());
    }

    [Fact]
    public async Task TwoReportersAtOnce_TheParentTakesTheEndOnce()
    {
        var host = new AgentTestHost();
        var (guardian, ward) = await StartAsync(host, "wait");
        await Raw(host).CancelWorkflowMembersAsync(ward, "ops", null, default);

        var catalog = (AgentCatalog)host.Services.GetService(typeof(AgentCatalog))!;
        var posts = await Task.WhenAll(
            ChildReports.PostAsync(host.Harness.Store, catalog, ward, host.Harness.Client.Clock, default).AsTask(),
            ChildReports.PostAsync(host.Harness.Store, catalog, ward, host.Harness.Client.Clock, default).AsTask());
        Assert.All(posts, p => Assert.Equal(ChildReportResult.Delivered, p));
        Assert.Equal(ChildReports.WaitKey(ward), Assert.Single(await host.Harness.Store.ListSignalsAsync(guardian)).WaitKey);
        await host.DrainAsync();

        var done = await RunAsync(host, guardian);
        Assert.StartsWith("cancelled:", OutcomeOf(done), StringComparison.Ordinal);
        Assert.Equal(["Start", "Merge"], done.History.Select(h => h.Node));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AReportThatFindsTheParentsInboxFull_ReachesItOnceThereIsRoom()
    {
        var host = new AgentTestHost(bounds: new StoreBounds { MaxPendingSignalsPerRun = 1 }, signalRetention: TimeSpan.FromMinutes(10));
        var (guardian, ward) = await StartAsync(host, "wait");
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(guardian, new Approve(true, "eve"), "noise"));

        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(AgentRunStatus.Completed, (await RunAsync(host, ward)).Status);
        Assert.Equal(AgentWaitReason.Child, (await RunAsync(host, guardian)).Wait?.Reason);

        await host.DrainAsync();
        Assert.Equal("completed approved", OutcomeOf(await RunAsync(host, guardian)));
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    public async Task AChainHoldsAtMostEightRuns(int depth, bool refused)
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete", depth), Acme);
        await host.DrainAsync();

        Assert.Equal("completed done", OutcomeOf(await RunAsync(host, guardian)));
        Assert.Equal(7, (await DescendantsAsync(host, guardian)).Count);
        var refusal = host.Log.Notes.Where(n => n.Contains("at most 8 runs", StringComparison.Ordinal)).ToList();
        Assert.Equal(refused ? 1 : 0, refusal.Count);
        if (refused)
        {
            Assert.StartsWith("ward 2 read: failed:", refusal[0], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ADisableAtTheChildsStart_HoldsTheParent_AndTheLiftStartsTheChild()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete"), Acme);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Definition("ward")));
        await host.DrainAsync();

        var held = await RunAsync(host, guardian);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (held.Status, held.Wait?.Reason));
        Assert.Empty(await DescendantsAsync(host, guardian));

        await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        await host.DrainAsync();
        Assert.Equal("completed done", OutcomeOf(await RunAsync(host, guardian)));
    }

    [Fact]
    public async Task StartingAChild_CountsAsANodeExecution()
    {
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            agentOptions: (type, options) =>
            {
                if (type == typeof(GuardianAgent))
                {
                    options.Limits(l => l.MaxNodeExecutions = 1);
                }
            });
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete"), Acme);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Definition("ward")));
        await host.DrainAsync();

        var failed = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Contains("MaxNodeExecutions", failed.FailureReason, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task ReadingAChildAsTheWrongStateType_FailsTheNode()
    {
        var host = new AgentTestHost(maxAttempts: 1);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete", ReadAsGuardian: true), Acme);
        await host.DrainAsync();

        var failed = await RunAsync(host, guardian);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Contains("GuardianState", failed.FailureReason, StringComparison.Ordinal);
        Assert.Contains("WardState", failed.FailureReason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Starts a guardian whose ward waits for an approval, and runs its start slot's first attempt on a store whose
    /// signal inbox fails once the ward is stored, so the attempt fails after it started the ward.
    /// </summary>
    private static async Task<(Guid Guardian, Guid Ward)> FailTheStartSlotAfterItStartedTheChildAsync(AgentTestHost host)
    {
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"), Acme);
        var root = await host.RunAttemptWithoutOutcomeAsync("w1");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output));
        var inboxDown = StoreSpy.Wrap(host.Harness.Store, method =>
        {
            if (method == nameof(ISignalInboxStore.DecideAsync))
            {
                throw new SimulatedCrash();
            }
        });
        JobRecord? start = null;
        await Assert.ThrowsAsync<SimulatedCrash>(() => host.RunAttemptWithoutOutcomeAsync("w1", store: inboxDown, afterClaim: job =>
        {
            start = job;
            return Task.CompletedTask;
        }));
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            start!.JobId, "w1", start.Attempt, new JobOutcome.Failure(host.Harness.Now, "the inbox was down"), host.Harness.Now));
        return (guardian, Assert.Single(await DescendantsAsync(host, guardian)));
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task AStartSlotWhoseRetryAControlHeld_AfterItsFailedAttemptStartedTheChild_StartsNoSecondChild(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await FailTheStartSlotAfterItStartedTheChildAsync(host);

        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(guardian)));
        await host.DrainAsync();
        var held = await RunAsync(host, guardian);
        Assert.Equal(
            (AgentRunStatus.Waiting, verb == ControlVerb.Disable ? AgentWaitReason.Paused : AgentWaitReason.Quarantined), (held.Status, held.Wait?.Reason));
        await (verb == ControlVerb.Disable
            ? host.Operator.LiftControlAsync(control.ControlId, "alice")
            : host.Operator.ReleaseQuarantineAsync(control.ControlId, "alice"));
        await host.DrainAsync();

        Assert.Equal([ward], await DescendantsAsync(host, guardian));
        Assert.Equal(ward, (await RunAsync(host, guardian)).Wait?.ChildRunId);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go"));
        await host.DrainAsync();
        var done = await RunAsync(host, guardian);
        Assert.Equal((AgentRunStatus.Completed, "completed approved"), (done.Status, OutcomeOf(done)));
        Assert.Empty(await LiveWatchesAsync(host));
    }

    [Fact]
    public async Task ACancelOfAStartSlotHeldTwice_CancelsTheChildItsFailedAttemptStarted()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await FailTheStartSlotAfterItStartedTheChildAsync(host);
        var first = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(guardian)));
        await host.DrainAsync();
        await host.Operator.LiftControlAsync(first.ControlId, "alice");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(guardian)));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await RunAsync(host, guardian)).Wait?.Reason);
        Assert.Equal(4, (await host.SlotsAsync(guardian)).Count);
        var pending = Assert.Single((await RunAsync(host, guardian)).Pending);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(pending.ExecutionId)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, guardian)).Status);
        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, ward)).Status);
    }

    public static TheoryData<ControlVerb, int, bool> HeldStartControls()
    {
        var rows = new TheoryData<ControlVerb, int, bool>();
        foreach (var verb in new[] { ControlVerb.Cancel, ControlVerb.Disable, ControlVerb.Quarantine, ControlVerb.Revoke })
        {
            foreach (var holds in new[] { 1, 2 })
            {
                rows.Add(verb, holds, true);
                rows.Add(verb, holds, false);
            }
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(HeldStartControls))]
    public async Task AnExecutionControlOnTheWaitingSlot_OrTheSlotThatRanTheStart_AfterTheStartSlotWasHeld_ReachesTheChild(
        ControlVerb verb, int holds, bool onTheWait)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await FailTheStartSlotAfterItStartedTheChildAsync(host);
        for (var hold = 0; hold < holds; hold++)
        {
            var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(guardian)));
            await host.DrainAsync();
            await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        }
        await host.DrainAsync();
        var slots = await host.SlotsAsync(guardian);
        Assert.Equal(holds + 3, slots.Count);
        var waiting = Assert.Single((await RunAsync(host, guardian)).Pending).ExecutionId;
        var start = slots.Single(s => LineageIds.Derive(s.JobId, LineageIds.Next) == waiting).JobId;

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(onTheWait ? waiting : start)));
        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.DrainAsync();

        await AssertTheControlReachedAsync(host, verb, ward);
        Assert.Equal([ward], await DescendantsAsync(host, guardian));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    [InlineData(ControlVerb.Revoke)]
    public async Task AnExecutionControlOnTheWaitingSlot_AppliedBeforeTheStartSlotCommitted_ReachesTheChild(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"), Acme);
        var root = await host.RunAttemptWithoutOutcomeAsync("w1");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output));
        var start = await host.RunAttemptWithoutOutcomeAsync("w1");
        var ward = Assert.Single(await DescendantsAsync(host, guardian));
        var waiting = LineageIds.Derive(start.Job.JobId, LineageIds.Next);
        Assert.Equal(JobState.Leased, (await host.Harness.Store.GetJobAsync(start.Job.JobId))!.State);
        Assert.NotNull(await host.Harness.Store.GetJobAsync(waiting));

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(waiting)));
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            start.Job.JobId, start.WorkerId, start.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: start.Output));
        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.DrainAsync();

        await AssertTheControlReachedAsync(host, verb, ward);
    }

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    [InlineData(ControlVerb.Revoke)]
    public async Task AnExecutionControlOnTheHeldSuccessorOfTheStartSlot_AppliedBeforeTheStartSlotCommitted_ReachesTheChild(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await FailTheStartSlotAfterItStartedTheChildAsync(host);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(guardian)));
        var retry = await host.RunAttemptWithoutOutcomeAsync("w1");
        Assert.Equal(AgentSlot.WireName, retry.Job.WireName);
        var held = LineageIds.Derive(retry.Job.JobId, LineageIds.Next);
        Assert.Equal(JobState.Leased, (await host.Harness.Store.GetJobAsync(retry.Job.JobId))!.State);
        Assert.NotNull(await host.Harness.Store.GetJobAsync(held));

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(held)));
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            retry.Job.JobId, retry.WorkerId, retry.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: retry.Output));
        await host.Operator.LiftControlAsync(disable.ControlId, "alice");
        await host.DrainAsync();
        await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go");
        await host.DrainAsync();

        await AssertTheControlReachedAsync(host, verb, ward);
        Assert.Equal([ward], await DescendantsAsync(host, guardian));
    }

    [Fact]
    public async Task ADrainOnTheWaitingSlot_NamesNoChildRun_AndADisableNamesTheChild()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (guardian, ward) = await StartAsync(host, "wait");
        var waiting = Assert.Single((await RunAsync(host, guardian)).Pending).ExecutionId;
        var controls = (IAgentControlStore)host.Harness.Store;

        var drain = await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(waiting)));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(waiting)));

        Assert.Null((await controls.GetControlAsync(drain.ControlId))!.ChildRunId);
        Assert.Equal(ward, (await controls.GetControlAsync(disable.ControlId))!.ChildRunId);
    }

    private static async Task AssertTheControlReachedAsync(AgentTestHost host, ControlVerb verb, Guid child)
    {
        var run = await RunAsync(host, child);
        switch (verb)
        {
            case ControlVerb.Cancel:
                Assert.Equal(AgentRunStatus.Cancelled, run.Status);
                break;
            case ControlVerb.Revoke:
                Assert.Equal(["*"], (await host.Operator.ExplainAsync(child))!.Revoked);
                break;
            default:
                Assert.Equal(
                    (AgentRunStatus.Waiting, verb == ControlVerb.Disable ? AgentWaitReason.Paused : AgentWaitReason.Quarantined),
                    (run.Status, run.Wait?.Reason));
                break;
        }
    }

    [Fact]
    public async Task ARerun_NeverReachesTheStartSlot_OrTheSlotThatTookTheChildsReport()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var taker = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("complete", FlakyMerge: true), Acme);
        await host.Harness.RunDueAsync();
        Assert.Equal(("Merge", 1), host.Log.Runs[^1]);
        var (retrying, _) = await FailTheStartSlotAfterItStartedTheChildAsync(host);

        foreach (var run in new[] { retrying, taker })
        {
            var refused = Assert.Single(await host.Operator.RerunRunAsync(run, "alice", "stuck"));
            Assert.Equal(AgentRerunOutcome.NotRerunnable, refused.Outcome);
        }
        await host.DrainAsync();
        var done = await RunAsync(host, taker);
        Assert.Equal((AgentRunStatus.Completed, "completed done"), (done.Status, OutcomeOf(done)));
    }
}
