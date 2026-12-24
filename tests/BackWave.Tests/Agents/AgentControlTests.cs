using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Tests.Agents;

public sealed class AgentControlTests
{
    private static readonly ApprovalState Forever = new("forever", null);

    private static AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope, string? capability = null)
        => new() { Verb = verb, Scope = scope, Capability = capability, Actor = "alice", Reason = "incident" };

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentControlMode.Cancel)]
    [InlineData(ControlVerb.Quarantine, AgentControlMode.Quarantine)]
    [InlineData(ControlVerb.Disable, AgentControlMode.Disable)]
    [InlineData(ControlVerb.Drain, AgentControlMode.Drain)]
    public async Task ARunStart_IsRefusedUnderAControlOfItsScope_AndStoresNothing(ControlVerb verb, AgentControlMode mode)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Attribute("tenant", "acme")));

        var refused = await Assert.ThrowsAsync<AgentStartRefusedException>(
            async () => await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("acme")));

        Assert.Equal(mode, refused.Decision.Mode);
        Assert.Empty(await host.Harness.Store.FindRunsAsync("tenant", "acme", null, 10));
        var other = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0), Tenant("globex"));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(other))!.Status);
    }

    [Fact]
    public async Task ARevoke_LetsTheRunGoOn_AndTheNodeSeesTheCapabilityTakenAway()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Run(runId), "payments"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0", "tick 1 without payments", "tick 2 without payments"], host.Log.Notes);
    }

    [Fact]
    public async Task AControlCommittedElsewhereAtT_HoldsAtEveryNodeStartFromTPlusFiveSeconds()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        var started = host.Harness.Now;
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10.5));
        Assert.Equal(11, host.Log.Notes.Count);

        var committedAt = host.Harness.Now;
        var drain = AgentControlScope.Run(runId);
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = Guid.NewGuid(),
                ScopeKind = drain.Kind,
                ScopeKey = drain.Key,
                ScopeValue = drain.Value,
                Verb = ControlVerb.Drain,
                Actor = "another process",
                Reason = "rollout",
            },
            null, committedAt);
        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        var lastTick = int.Parse(host.Log.Notes[^1]["tick ".Length..]);
        Assert.True(started + lastTick * TickerAgent.Interval < committedAt + AgentControlSnapshot.MaxAge,
            $"tick {lastTick} started {started + lastTick * TickerAgent.Interval:O}, after the control held from {committedAt + AgentControlSnapshot.MaxAge:O}");
    }

    [Theory]
    [InlineData(ControlVerb.Drain, AgentRunStatus.Drained)]
    [InlineData(ControlVerb.Cancel, AgentRunStatus.Cancelled)]
    public async Task ARunThatAControlEndsAtANodeStart_KeepsTheNodeExecutionsItRan(ControlVerb verb, AgentRunStatus status)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(3.5));
        var scope = AgentControlScope.Run(runId);
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = Guid.NewGuid(), ScopeKind = scope.Kind, ScopeKey = scope.Key, ScopeValue = scope.Value, Verb = verb, Actor = "alice", Reason = "incident",
            },
            null, host.Harness.Now);

        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(status, run.Status);
        Assert.Equal(host.Log.Notes.Count, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ASlotASweepWakesBeforeItsDueTime_ReadsTheControlsFresh()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);

        var drain = AgentControlScope.Run(runId);
        var controlId = Guid.NewGuid();
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = controlId,
                ScopeKind = drain.Kind,
                ScopeKey = drain.Key,
                ScopeValue = drain.Value,
                Verb = ControlVerb.Drain,
                Actor = "another process",
                Reason = "rollout",
            },
            AgentControlSweep.First(controlId, "default", host.Harness.Now), host.Harness.Now);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));
    }

    [Fact]
    public async Task AControlAppliedThroughThisProcess_HoldsAtTheNextNodeStart()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10.5));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal("tick 10", host.Log.Notes[^1]);
    }

    [Fact]
    public async Task AScopeCancel_EndsAWaitingRunOfItsScope_RefusesNewStarts_AndALiftOnlyReopensStarts()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var acme = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("acme"));
        var globex = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("globex"));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(acme))!.Status);

        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Attribute("tenant", "acme")));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(acme))!.Status);
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(globex))!.Status);
        await Assert.ThrowsAsync<AgentStartRefusedException>(async () => await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("acme")));

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("acme"));
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(acme))!.Status);
    }

    [Fact]
    public async Task ARunStartedWhileTheFirstSweepPaged_IsCancelledByTheSecond()
    {
        var host = new AgentTestHost();
        var store = host.Harness.Store;
        var warm = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.Harness.RunDueAsync();

        using var racing = store.BeginTransaction();
        var late = await StartRunAsync(host, racing, Tenant("acme"));
        var scope = AgentControlScope.Attribute("tenant", "acme");
        var controlId = Guid.NewGuid();
        await store.ApplyControlAsync(
            new NewControl
            {
                ControlId = controlId,
                ScopeKind = scope.Kind,
                ScopeKey = scope.Key,
                ScopeValue = scope.Value,
                Verb = ControlVerb.Cancel,
                Actor = "another process",
                Reason = "incident",
            },
            AgentControlSweep.First(controlId, "default", host.Harness.Now), host.Harness.Now);
        await host.Harness.RunDueAsync();
        racing.Commit();
        await host.Harness.RunDueAsync();
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(late))!.Status);

        await host.Harness.AdvanceAsync(AgentControlSnapshot.MaxAge);

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(late))!.Status);
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(warm))!.Status);
    }

    [Fact]
    public async Task AKeyedTagThatAHandlerAdds_DoesNotBringARunUnderTheControlOfThatAttribute()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var tagged = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "w1", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now,
            addedTags: JobTags.From([JobTag.Keyed("tenant", "acme")]), output: attempt.Output));
        Assert.Contains(JobTag.Keyed("tenant", "acme"), (await host.Harness.Store.GetJobAsync(attempt.Job.JobId))!.Tags);
        var attributed = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("acme"));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Attribute("tenant", "acme")));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(tagged))!.Status);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(attributed))!.Status);
    }

    [Fact]
    public async Task AnExecutionControlsId_ReusedAtAnotherScope_IsAConflict()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        var waiting = (await host.SlotsAsync(runId)).Single(s => !s.State.IsTerminal());
        var onExecution = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(waiting.JobId)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.ApplyControlAsync(
            Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "acme")) with { ControlId = onExecution.ControlId }));

        Assert.Contains("already exists with other content", error.Message);
    }

    [Fact]
    public async Task CancellingOneExecution_ReadsCancelledForTheRun()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        var waiting = (await host.SlotsAsync(runId)).Single(s => !s.State.IsTerminal());

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(waiting.JobId)));
        await host.DrainAsync();

        Assert.Equal(JobState.Cancelled, (await host.Harness.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ARunCancelledWhileANodeRuns_ReadsCancelled_WhenTheNodeCannotAppendItsSuccessor()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 5));

        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1", afterClaim: async _ =>
            await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowMembersAsync(runId, "operator", null, default));
        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "w1", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal(1, run.Totals.NodeExecutions);
        Assert.Equal("Tick", Assert.Single(run.History).Node);
        Assert.Single(await host.SlotsAsync(runId));
        Assert.True(await EndedAfterItsNodeAsync(host, runId));
    }

    [Fact]
    public async Task ARunCancelledWhileItsWokenSlotRuns_ReadsCancelled_AndTakesNoSignal()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "alice");

        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1", afterClaim: async _ =>
            await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowMembersAsync(runId, "operator", null, default));
        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "w1", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Null(Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).ConsumedBy);
        Assert.Equal((1, "Ask"), (run.Totals.NodeExecutions, Assert.Single(run.History).Node));
        Assert.False(await EndedAfterItsNodeAsync(host, runId));
    }

    [Fact]
    public async Task ARunCancelledWhileItsWokenNodeAppendsItsNextWait_ListsThatNodeInItsHistory()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        await host.DrainAsync();
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "answer-1");
        var cancelling = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AroundAppend = async append =>
            {
                await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelWorkflowMembersAsync(runId, "operator", null, default);
                return await append();
            },
        };

        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1", store: cancelling);
        await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, "w1", attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal(["alice"], host.Log.Notes);
        Assert.Equal(2, run.Totals.NodeExecutions);
        Assert.Equal(["Collect", "Collect"], run.History.Select(e => e.Node));
        Assert.True(await EndedAfterItsNodeAsync(host, runId));
    }

    internal static void ViewRuns(AgentControlGates gates) => gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);

    internal static async Task<bool> EndedAfterItsNodeAsync(AgentTestHost host, Guid runId)
        => Assert.IsType<AgentSlotDecision.End>((await host.Monitor.ListSlotsAsync(runId))!.Slots[^1].Decision).NodeRan;

    [Fact]
    public async Task ADrainedRunReadsDrained_AndTheDrainStatusIsEmptyWhenTheScopesLastRunEnds()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var shortRun = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 3), Tenant("acme"));
        var longRun = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1_000), Tenant("acme"));
        var scope = AgentControlScope.Attribute("tenant", "acme");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, scope));
        Assert.Equal(new AgentDrainStatus(2), await host.Operator.DrainStatusAsync(scope));
        await Assert.ThrowsAsync<AgentStartRefusedException>(async () => await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1), Tenant("acme")));

        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(shortRun))!.Status);
        var stillRunning = await host.Operator.DrainStatusAsync(scope);
        Assert.False(stillRunning.Empty);
        Assert.Equal(1, stillRunning.LiveRuns);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(longRun)));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(longRun))!.Status);
        Assert.True((await host.Operator.DrainStatusAsync(scope)).Empty);
        var explained = (await host.Operator.ExplainAsync(longRun))!;
        Assert.Equal(AgentControlMode.Drain, explained.Mode);
        Assert.Contains(explained.Reasons, r => r.StartsWith($"Drain run {longRun:D}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNoGateSet_EveryOperatorCallIsDenied()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1));
        var @operator = host.Operator;
        var existing = Guid.NewGuid();
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = existing,
                ScopeKind = ControlScopeKind.Level,
                ScopeKey = "global",
                ScopeValue = "*",
                Verb = ControlVerb.Drain,
                Actor = "alice",
                Reason = "maintenance",
            },
            null, host.Harness.Now);

        foreach (var verb in Enum.GetValues<ControlVerb>())
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.ApplyControlAsync(Control(verb, AgentControlScope.Global)));
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.LiftControlAsync(existing, "bob"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.LiftControlAsync(Guid.NewGuid(), "bob"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.ReleaseQuarantineAsync(existing, "bob"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.ReleaseQuarantineAsync(Guid.NewGuid(), "bob"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.ListControlsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.ExplainAsync(runId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await @operator.DrainStatusAsync(AgentControlScope.Global));
        Assert.Equal(1, await host.Harness.Store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task AGateReceivesTheRequest_SoATenantAdminControlsOnlyItsOwnTenant()
    {
        var host = new AgentTestHost(gates: gates => gates.AuthorizeDisable = (request, _) => ValueTask.FromResult(
            request is AgentOperatorRequest.Apply { Control.Scope: { Key: "tenant", Value: "acme" } }));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "acme")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "globex"))));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Attribute("tenant", "acme"))));

        Assert.Single((await host.Harness.Store.ReadControlsAsync()).Active);
    }

    private static readonly Guid Someone = Guid.Parse("0193a1b2-0000-7000-8000-0000000000aa");

    private static readonly Dictionary<string, (Action<AgentControlGates, Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>> Set, AgentOperatorRequest Request)> GateFamilies = new()
    {
        ["cancel"] = ((g, f) => g.AuthorizeCancel = f, new AgentOperatorRequest.Apply(Control(ControlVerb.Cancel, AgentControlScope.Global))),
        ["quarantine"] = ((g, f) => g.AuthorizeQuarantine = f, new AgentOperatorRequest.Apply(Control(ControlVerb.Quarantine, AgentControlScope.Global))),
        ["disable"] = ((g, f) => g.AuthorizeDisable = f, new AgentOperatorRequest.Apply(Control(ControlVerb.Disable, AgentControlScope.Global))),
        ["drain"] = ((g, f) => g.AuthorizeDrain = f, new AgentOperatorRequest.Apply(Control(ControlVerb.Drain, AgentControlScope.Global))),
        ["revoke"] = ((g, f) => g.AuthorizeRevoke = f, new AgentOperatorRequest.Apply(Control(ControlVerb.Revoke, AgentControlScope.Global, "payments"))),
        ["release"] = ((g, f) => g.AuthorizeRelease = f, new AgentOperatorRequest.Release(Someone, null, "bob")),
        ["rerun"] = ((g, f) => g.AuthorizeRerun = f, new AgentOperatorRequest.Rerun(Someone, "bob", "stuck")),
        ["rerun-run"] = ((g, f) => g.AuthorizeRerun = f, new AgentOperatorRequest.RerunRun(Someone, "bob", "stuck")),
        ["budget"] = ((g, f) => g.AuthorizeBudget = f, new AgentOperatorRequest.SetBudget(
            new AgentBudgetRequest { Scope = AgentBudgetScope.Global, Unit = "cents", Mode = BudgetMode.Hard, Limit = 5_000, Actor = "alice" })),
        ["remove-exporter"] = ((g, f) => g.AuthorizeRemoveExporter = f, new AgentOperatorRequest.RemoveExporter("siem", "bob")),
        ["list"] = ((g, f) => g.AuthorizeView = f, new AgentOperatorRequest.List()),
        ["explain"] = ((g, f) => g.AuthorizeView = f, new AgentOperatorRequest.Explain(Someone)),
        ["drain-status"] = ((g, f) => g.AuthorizeView = f, new AgentOperatorRequest.DrainStatus(AgentControlScope.Global)),
        ["list-exporters"] = ((g, f) => g.AuthorizeView = f, new AgentOperatorRequest.ListExporters()),
        ["lift-of-no-control"] = ((g, f) => g.AuthorizeView = f, new AgentOperatorRequest.Lift(Someone, null, "bob")),
        ["view-definition"] = ((g, f) => g.AuthorizeViewRuns = f, new AgentOperatorRequest.ViewDefinition("ticker")),
        ["view-budgets"] = ((g, f) => g.AuthorizeViewRuns = f, new AgentOperatorRequest.ViewBudgets(Someone)),
        ["view-slots"] = ((g, f) => g.AuthorizeViewRuns = f, new AgentOperatorRequest.ViewSlots(Someone)),
        ["list-runs"] = ((g, f) => g.AuthorizeViewRuns = f, new AgentOperatorRequest.ListRuns(new AgentRunFilter())),
        ["view-slot-states"] = ((g, f) => g.AuthorizeViewRunState = f, new AgentOperatorRequest.ViewSlotStates(Someone, Someone)),
    };

    public static TheoryData<string> GateFamilyNames => [.. GateFamilies.Keys];

    private static void OpenEveryGate(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeBudget = gates.AuthorizeRemoveExporter = gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
    }

    private static async Task<AgentControl> StoredControlAsync(AgentTestHost host, ControlVerb verb)
    {
        var controlId = Guid.NewGuid();
        await host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = controlId, ScopeKind = ControlScopeKind.Level, ScopeKey = "global", ScopeValue = "*", Verb = verb, Actor = "alice", Reason = "maintenance",
            },
            null, host.Harness.Now);
        return AgentControl.Of((await host.Harness.Store.GetControlAsync(controlId))!);
    }

    [Theory]
    [MemberData(nameof(GateFamilyNames))]
    public async Task CanAsync_IsTrueOnlyWhenTheGateOfTheRequestAllowsIt(string family)
    {
        var (set, request) = GateFamilies[family];
        var unset = new AgentTestHost();
        var allowing = new AgentTestHost(gates: g => set(g, (_, _) => ValueTask.FromResult(true)));
        var denying = new AgentTestHost(gates: g =>
        {
            OpenEveryGate(g);
            set(g, (_, _) => ValueTask.FromResult(false));
        });

        Assert.Equal(
            (false, true, false),
            (await unset.Operator.CanAsync(request), await allowing.Operator.CanAsync(request), await denying.Operator.CanAsync(request)));
    }

    [Fact]
    public async Task CanAsync_OfALiftOrARelease_AsksAboutTheStoredControl_WhateverControlTheRequestCarries()
    {
        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(gates: g =>
        {
            g.AuthorizeDisable = (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(true);
            };
            g.AuthorizeRelease = (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(request is AgentOperatorRequest.Release { Control.Verb: ControlVerb.Quarantine });
            };
        });
        var disable = await StoredControlAsync(host, ControlVerb.Disable);
        var quarantine = await StoredControlAsync(host, ControlVerb.Quarantine);

        Assert.True(await host.Operator.CanAsync(new AgentOperatorRequest.Lift(disable.ControlId, null, "bob")));
        Assert.True(await host.Operator.CanAsync(new AgentOperatorRequest.Lift(disable.ControlId, quarantine, "bob")));
        Assert.False(await host.Operator.CanAsync(new AgentOperatorRequest.Lift(quarantine.ControlId, disable, "bob")));
        Assert.True(await host.Operator.CanAsync(new AgentOperatorRequest.Release(quarantine.ControlId, null, "bob")));
        Assert.False(await host.Operator.CanAsync(new AgentOperatorRequest.Release(disable.ControlId, quarantine, "bob")));

        Assert.Equal(
            [
                new AgentOperatorRequest.Lift(disable.ControlId, disable, "bob"),
                new AgentOperatorRequest.Lift(disable.ControlId, disable, "bob"),
                new AgentOperatorRequest.Release(quarantine.ControlId, quarantine, "bob"),
                new AgentOperatorRequest.Release(disable.ControlId, disable, "bob"),
            ],
            asked);
    }

    [Fact]
    public async Task CanAsync_WritesNothing_EvenWhenEveryGateAllows()
    {
        var host = new AgentTestHost(gates: OpenEveryGate);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1_000));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        var stored = await StoredControlAsync(host, ControlVerb.Disable);
        var epoch = await host.Harness.Store.ReadControlEpochAsync();
        var records = (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = 500 })).Count;

        foreach (var request in GateFamilies.Values.Select(f => f.Request).Concat(
            [
                new AgentOperatorRequest.Lift(stored.ControlId, null, "bob"),
                new AgentOperatorRequest.Rerun(root, "bob", "stuck"),
                new AgentOperatorRequest.RerunRun(runId, "bob", "stuck"),
            ]))
        {
            Assert.True(await host.Operator.CanAsync(request), $"{request}");
        }

        Assert.Equal(epoch, await host.Harness.Store.ReadControlEpochAsync());
        Assert.Equal([stored.ControlId], (await host.Harness.Store.ReadControlsAsync()).Active.Select(c => c.ControlId));
        Assert.Equal(records, (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = 500 })).Count);
        Assert.Equal([root], (await host.SlotsAsync(runId)).Select(s => s.JobId));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await host.Operator.CanAsync(null!));
    }

    [Fact]
    public async Task AnExplain_ListsOneMatchPerReason_InItsOrder_WithTheModeAndTheCapabilityEachControlSets()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1_000));
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Capability("payments")));
        var revoke = await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Global, "mail.send"));

        var explained = (await host.Operator.ExplainAsync(runId))!;

        Assert.Equal(AgentControlMode.Quarantine, explained.Mode);
        Assert.Equal(3, explained.Reasons.Count);
        Assert.Equal(explained.Reasons.Select(r => Guid.Parse(r[(r.LastIndexOf('[') + 1)..^1])), explained.Matches.Select(m => m.ControlId));
        Assert.Equal(
            [
                new AgentControlMatch(quarantine.ControlId, ControlVerb.Quarantine, AgentControlScope.Run(runId), AgentControlMode.Quarantine, null, "alice", "incident"),
                new AgentControlMatch(disable.ControlId, ControlVerb.Disable, AgentControlScope.Capability("payments"), AgentControlMode.Proceed, "payments", "alice", "incident"),
                new AgentControlMatch(revoke.ControlId, ControlVerb.Revoke, AgentControlScope.Global, AgentControlMode.Proceed, "mail.send", "alice", "incident"),
            ],
            explained.Matches.OrderBy(m => m.Verb == ControlVerb.Quarantine ? 0 : m.Verb == ControlVerb.Disable ? 1 : 2));
    }

    [Fact]
    public async Task ARevokeOrAQuarantine_IsNeverLifted_AndAnApplyIsKeyedByItsControlId()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var revoke = Control(ControlVerb.Revoke, AgentControlScope.Global, "payments");
        var first = await host.Operator.ApplyControlAsync(revoke);
        var again = await host.Operator.ApplyControlAsync(revoke);
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Global));

        Assert.Equal(first, again);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.LiftControlAsync(first.ControlId, "bob"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.LiftControlAsync(quarantine.ControlId, "bob"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.ApplyControlAsync(revoke with { Reason = "other" }));
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global, "payments")));
        Assert.Equal(2, (await host.Operator.ListControlsAsync()).Count);
    }

    [Fact]
    public async Task TheCleanup_DeletesTheControlsOfAPurgedRun_AndKeepsTheScopeControls()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 0));
        await host.DrainAsync();
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        var scope = await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Attribute("tenant", "acme")));
        await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 100);
        var cleanup = new AgentCleanup(host.Harness.Store, null, host.Harness.Client.Clock, NullLogger<AgentCleanup>.Instance);

        await cleanup.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((await host.Operator.ListControlsAsync()).Count > 1)
        {
            await Task.Delay(10, timeout.Token);
        }
        await cleanup.StopAsync(CancellationToken.None);

        Assert.Equal([scope.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentRunStatus.Cancelled)]
    [InlineData(ControlVerb.Drain, AgentRunStatus.Drained)]
    public async Task AnExecutionControl_AppliedWhileItsNodeDelays_EndsTheRunAtThePassThroughSlot(ControlVerb verb, AgentRunStatus status)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(attempt.Job.JobId)));
        await ReportSuccessAsync(host, attempt);
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(status, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0"], host.Log.Notes);
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal()));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentRunStatus.Cancelled)]
    [InlineData(ControlVerb.Drain, AgentRunStatus.Drained)]
    public async Task AnExecutionControl_AppliedWhileItsNodeFansOut_EndsTheRunAtThePassThroughSlot(ControlVerb verb, AgentRunStatus status)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(attempt.Job.JobId)));
        await ReportSuccessAsync(host, attempt);
        await host.DrainAsync();

        Assert.Equal(status, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Runs);
        Assert.Equal(2, (await host.SlotsAsync(runId)).Count);
    }

    [Fact]
    public async Task AnExecutionDrainAppliedBeforeItsSlotStarts_LetsThatNodeFinish_AndEndsTheRunAfterIt()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 100));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(entropy.RootSlotId)));
        await host.Harness.AdvanceAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0"], host.Log.Notes);
    }

    [Fact]
    public async Task EveryVerbAtCapabilityScope_IsApplied()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);

        foreach (var verb in Enum.GetValues<ControlVerb>())
        {
            await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Capability("payments")));
        }

        Assert.Equal(Enum.GetValues<ControlVerb>().Length, (await host.Operator.ListControlsAsync()).Count);
    }

    [Fact]
    public async Task ARunDrain_EndsARunThatWaitsForASignalWithNoDeadline()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.True((await host.Operator.DrainStatusAsync(AgentControlScope.Run(runId))).Empty);
        Assert.Empty(host.Log.Notes);
    }

    [Fact]
    public async Task ADrainSweepThatPausesAcrossTheLift_WakesNoSlotThatWaitsForASignal()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var waiting = Assert.Single(await host.SlotsAsync(runId), slot => !slot.State.IsTerminal());
        Assert.True(waiting.DueTime > host.Harness.Now + TimeSpan.FromDays(1));
        var drain = await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        var paused = new PausingPageReadStore(host.Harness.Store, () => host.Operator.LiftControlAsync(drain.ControlId, "bob").AsTask());

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: paused, claimAt: host.Harness.Now + AgentControlSnapshot.MaxAge);
        await host.DrainAsync();

        var after = (await host.Harness.Store.GetJobAsync(waiting.JobId))!;
        Assert.Equal((JobState.Scheduled, 0, waiting.DueTime), (after.State, after.Attempt, after.DueTime));
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ARefresherPassWhileADrainSweepWakesARun_LeavesTheRunToTheNextPass_WhichListsItAsTheWakeLeftIt()
    {
        var host = new AgentTestHost(gates: gates =>
        {
            AgentTestHost.AllowEverything(gates);
            gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
        });
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        await host.RefreshAsync();
        Assert.Equal(AgentRunStatus.Waiting, Assert.Single((await host.Monitor.ListRunsAsync()).Runs).Status);
        await host.Harness.AdvanceAsync(AgentTestHost.RefreshGap);
        var passing = new PassingWakeStore(host.Harness.Store, () => host.RefreshAsync().AsTask());

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: passing, claimAt: host.Harness.Now + AgentControlSnapshot.MaxAge);
        await host.RefreshAsync();

        Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(AgentRunStatus.Running, Assert.Single((await host.Monitor.ListRunsAsync()).Runs).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelSweepThatPausesAcrossTheLift_CancelsNothingAfterIt_AndTheRunGoesOn(bool ofTheExecution)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("acme"));
        await host.DrainAsync();
        var waiting = Assert.Single(await host.SlotsAsync(runId), slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(Control(
            ControlVerb.Cancel, ofTheExecution ? AgentControlScope.Execution(waiting.JobId) : AgentControlScope.Attribute("tenant", "acme")));
        var paused = new PausingPageReadStore(host.Harness.Store, () => host.Operator.LiftControlAsync(cancel.ControlId, "bob").AsTask());

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: paused);
        await host.DrainAsync();

        Assert.Equal(JobState.Scheduled, (await host.Harness.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "alice");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelSweepAttemptThatFailsAfterItMarksTheRun_ThenTheLift_TheRetryStillEndsTheRunCancelled(bool ofTheAttribute)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever, Tenant("acme"));
        await host.DrainAsync();
        var waiting = Assert.Single(await host.SlotsAsync(runId), slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(Control(
            ControlVerb.Cancel, ofTheAttribute ? AgentControlScope.Attribute("tenant", "acme") : AgentControlScope.Run(runId)));

        await Assert.ThrowsAsync<TimeoutException>(() => host.RunAttemptWithoutOutcomeAsync("sweeper", store: new FailingAfterMarkStore(host.Harness.Store)));
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.DrainAsync();

        Assert.Equal(JobState.Cancelled, (await host.Harness.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AnExecutionCancelSweepAttemptThatFailsAfterItMarksTheChildRun_ThenTheLift_TheRetryStillEndsTheChildCancelled()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"), Tenant("acme"));
        await host.DrainAsync();
        var wait = (await host.Agents.GetRunAsync(guardian))!.Wait!;
        var ward = wait.ChildRunId!.Value;
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(wait.ExecutionId!.Value)));

        await Assert.ThrowsAsync<TimeoutException>(() => host.RunAttemptWithoutOutcomeAsync("sweeper", store: new FailingAfterMarkStore(host.Harness.Store)));
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(ward))!.Status);
        Assert.All(await host.SlotsAsync(ward), slot => Assert.True(slot.State.IsTerminal()));
    }

    [Fact]
    public async Task ARunCancelLiftedAfterItsSweepCancelledTheParent_LeavesTheParentCancelled_AndTheChildItHadNotReachedGoesOnToItsEnd()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"), Tenant("acme"));
        await host.DrainAsync();
        var ward = (await host.Agents.GetRunAsync(guardian))!.Wait!.ChildRunId!.Value;
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(guardian)));
        var paused = new PausingPageReadStore(host.Harness.Store, () => host.Operator.LiftControlAsync(cancel.ControlId, "bob").AsTask(), "$ancestor");

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: paused);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(guardian))!.Status);
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(ward))!.Status);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(ward, new Approve(true, "bob"), "go"));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(ward))!.Status);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(guardian))!.Status);
    }

    [Fact]
    public async Task AnAttributeCancelLiftedAfterItsSweepCancelledAChildBeforeItsParent_LetsTheParentGoOn_WithTheChildsEndAsCancelled()
    {
        var host = new AgentTestHost(new LastRunIdEntropy(), gates: AgentTestHost.AllowEverything);
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"), Tenant("acme"));
        await host.DrainAsync();
        var ward = (await host.Agents.GetRunAsync(guardian))!.Wait!.ChildRunId!.Value;
        Assert.Equal([ward, guardian], await host.Harness.Store.FindRunsAsync("tenant", "acme", null, 10));
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Attribute("tenant", "acme")));
        var paused = new PausingPageReadStore(host.Harness.Store, () => host.Operator.LiftControlAsync(cancel.ControlId, "bob").AsTask(), "$ancestor");

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: paused);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(ward))!.Status);
        var parent = (await host.Agents.GetRunAsync(guardian))!;
        Assert.Equal(AgentRunStatus.Completed, parent.Status);
        Assert.StartsWith("cancelled:", parent.State.Deserialize(ChildTestJson.Default.GuardianState)!.Outcome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AScopeAttributeNamedCapability_IsAnAttribute_NotTheCapabilityLevel()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var scope = AgentControlScope.Attribute("capability", "payments");

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, scope));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, scope, capability: "email"));

        Assert.Equal(2, (await host.Operator.ListControlsAsync()).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExecutionDrain_EndsARunThatWaitsForASignalWithNoDeadline_AtTheFirstSweep(bool ofTheSlotItWaitsIn)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, waiting.Status);
        var execution = ofTheSlotItWaitsIn
            ? Assert.Single(await host.SlotsAsync(runId), slot => !slot.State.IsTerminal()).JobId
            : Assert.Single(waiting.History).ExecutionId;
        var scope = AgentControlScope.Execution(execution);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, scope));
        await host.Harness.AdvanceAsync(AgentControlSnapshot.MaxAge + TimeSpan.FromSeconds(1));

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.True((await host.Operator.DrainStatusAsync(scope)).Empty);
        Assert.Empty(host.Log.Notes);
    }

    [Fact]
    public async Task AnExecutionDrainOfTheNodeThatDelayed_EndsTheRunBeforeTheDelayedNode()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        var delayed = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, delayed.Status);
        var sleep = delayed.History[0];
        Assert.Equal("Sleep", sleep.Node);
        var scope = AgentControlScope.Execution(sleep.ExecutionId);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, scope));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.True((await host.Operator.DrainStatusAsync(scope)).Empty);
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));
    }

    [Fact]
    public async Task ARunStartedWhileACancelOfItsScopeCommits_CancelsItself()
    {
        var entropy = new RacingEntropy();
        var host = new AgentTestHost(entropy);
        entropy.BeforeRootSlot = () => host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = Guid.NewGuid(),
                ScopeKind = ControlScopeKind.Attribute,
                ScopeKey = "tenant",
                ScopeValue = "acme",
                Verb = ControlVerb.Cancel,
                Actor = "another process",
                Reason = "incident",
            },
            null, host.Harness.Now).AsTask();

        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 5), Tenant("acme"));

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(JobState.Cancelled, Assert.Single(await host.SlotsAsync(runId)).State);
    }

    [Fact]
    public async Task AStoreErrorAfterTheRunCommits_DoesNotFailTheStart_AndTheRunGoesOn()
    {
        var host = new AgentTestHost();
        var store = new AfterStartStore(host.Harness.Store) { EpochFails = true };
        var client = new AgentClient(
            store, host.Harness.Client.Clock, host.Services.GetRequiredService<AgentCatalog>(), host.Services.GetRequiredService<IAgentEntropy>(),
            NullLogger<AgentClient>.Instance);

        var runId = await client.StartAsync<TickerAgent, TickState>(new TickState(0, 2));

        Assert.True(store.Started);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AControlOnARunThatIsGone_WhichTheCleanupDeletesBeforeTheReadBack_ReturnsTheControlAsApplied()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var store = new AfterStartStore(host.Harness.Store) { CleansUpAfterApply = true };
        var @operator = new BackWaveOperator(store, host.Harness.Client.Clock).Agents(host.Services);
        var request = Control(ControlVerb.Drain, AgentControlScope.Run(Guid.NewGuid()));
        var epochBefore = await host.Harness.Store.ReadControlEpochAsync();

        var control = await @operator.ApplyControlAsync(request);

        Assert.Null(await host.Harness.Store.GetControlAsync(request.ControlId));
        Assert.Equal(
            new AgentControl(request.ControlId, ControlVerb.Drain, request.Scope, null, "alice", "incident", host.Harness.Now, epochBefore + 1, null, null),
            control);
    }

    [Fact]
    public async Task ARunWhoseStartMeetsACancelThatIsLiftedBeforeTheStartCancelsIt_GoesOn()
    {
        var entropy = new RacingEntropy();
        var host = new AgentTestHost(entropy);
        var cancelId = Guid.NewGuid();
        entropy.BeforeRootSlot = () => host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = cancelId,
                ScopeKind = ControlScopeKind.Attribute,
                ScopeKey = "tenant",
                ScopeValue = "acme",
                Verb = ControlVerb.Cancel,
                Actor = "another process",
                Reason = "incident",
            },
            null, host.Harness.Now).AsTask();
        var store = new AfterStartStore(host.Harness.Store)
        {
            AfterControlsRead = () => host.Harness.Store.LiftControlAsync(cancelId, "bob", null, host.Harness.Now).AsTask(),
        };
        var client = new AgentClient(
            store, host.Harness.Client.Clock, host.Services.GetRequiredService<AgentCatalog>(), entropy, NullLogger<AgentClient>.Instance);

        var runId = await client.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("acme"));

        Assert.NotNull((await host.Harness.Store.GetControlAsync(cancelId))!.LiftedAt);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task ARunStartThatStopsBetweenItsCancelMarkAndItsSlotCancels_WithTheLiftBetween_RunsOneNode_AndEndsCancelled()
    {
        var entropy = new RacingEntropy();
        var host = new AgentTestHost(entropy);
        var cancelId = Guid.NewGuid();
        entropy.BeforeRootSlot = () => host.Harness.Store.ApplyControlAsync(
            new NewControl
            {
                ControlId = cancelId,
                ScopeKind = ControlScopeKind.Attribute,
                ScopeKey = "tenant",
                ScopeValue = "acme",
                Verb = ControlVerb.Cancel,
                Actor = "another process",
                Reason = "incident",
            },
            null, host.Harness.Now).AsTask();
        var store = new AfterStartStore(host.Harness.Store)
        {
            AfterMark = async () =>
            {
                await host.Harness.Store.LiftControlAsync(cancelId, "bob", null, host.Harness.Now);
                throw new TimeoutException("The process stopped.");
            },
        };
        var client = new AgentClient(
            store, host.Harness.Client.Clock, host.Services.GetRequiredService<AgentCatalog>(), entropy, NullLogger<AgentClient>.Instance);

        var runId = await client.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("acme"));
        Assert.NotNull((await host.Harness.Store.GetControlAsync(cancelId))!.LiftedAt);
        await host.DrainAsync();

        Assert.Equal(["tick 0"], host.Log.Notes);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(false, "names a child run")]
    [InlineData(true, "names a run")]
    public async Task AControlAtAnotherScope_ThatNamesARunOrAChildRun_IsRefusedNamingTheFieldItSets(bool runId, string named)
    {
        var store = new InMemoryJobStore();
        var control = Control(ControlVerb.Disable) with { RunId = runId ? Guid.NewGuid() : null, ChildRunId = runId ? null : Guid.NewGuid() };

        var refused = await Assert.ThrowsAsync<ArgumentException>(async () => await store.ApplyControlAsync(control, null, DateTimeOffset.UnixEpoch));

        Assert.StartsWith($"Control {control.ControlId} {named},", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheControlCopy_AgesByElapsedTime_NotByTheWallClock()
    {
        var store = new InMemoryJobStore();
        var clock = new SteppedClock { Wall = DateTimeOffset.UnixEpoch.AddYears(56) };
        var snapshot = AgentControlSnapshot.For(store);
        Assert.Empty((await snapshot.ReadAsync(clock, fresh: false, CancellationToken.None)).Active);
        await store.ApplyControlAsync(Control(ControlVerb.Drain), null, clock.Wall);

        clock.Elapsed = TimeSpan.FromSeconds(6);
        clock.Wall += TimeSpan.FromSeconds(3);

        Assert.Single((await snapshot.ReadAsync(clock, fresh: false, CancellationToken.None)).Active);
    }

    [Fact]
    public async Task AnInvalidate_IsNotUndoneByAReadThatStartedBeforeIt()
    {
        var store = new SlowReadStore(new InMemoryJobStore());
        var clock = new SteppedClock { Wall = DateTimeOffset.UnixEpoch.AddYears(56) };
        var snapshot = AgentControlSnapshot.For(store);
        var slowRead = snapshot.ReadAsync(clock, fresh: false, CancellationToken.None).AsTask();
        await store.Reading.Task;

        await store.ApplyControlAsync(Control(ControlVerb.Drain), null, clock.Wall);
        snapshot.Invalidate(await store.ReadControlEpochAsync());
        store.Release.SetResult();
        Assert.Empty((await slowRead).Active);

        Assert.Single((await snapshot.ReadAsync(clock, fresh: false, CancellationToken.None)).Active);
    }

    [Fact]
    public async Task AJobCancelOfASlot_IsRefused_AndTheRunCompletes()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var slot = Assert.Single(await host.SlotsAsync(runId), s => !s.State.IsTerminal());

        Assert.Equal(
            CancelResult.Refused,
            await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).CancelJobAsync(slot.JobId, "mallory"));

        Assert.Equal(JobState.Scheduled, (await host.Harness.Store.GetJobAsync(slot.JobId))!.State);
        Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(slot.JobId.ToString()));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AJobRescheduleOfADelayedSlot_IsRefused_AndTheSlotKeepsItsDueTime()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var delayed = Assert.Single(await host.SlotsAsync(runId), s => !s.State.IsTerminal());

        Assert.Equal(
            RescheduleResult.Refused,
            await new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).RescheduleAsync(delayed.JobId, host.Harness.Now.AddDays(1), "mallory"));

        Assert.Equal(delayed.DueTime, (await host.Harness.Store.GetJobAsync(delayed.JobId))!.DueTime);
        Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(delayed.JobId.ToString()));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task TheCleanup_LogsAStoreError_AndKeepsRunning()
    {
        var store = new FailingCleanupStore(new InMemoryJobStore());
        var cleanup = new AgentCleanup(store, null, TimeProvider.System, NullLogger<AgentCleanup>.Instance);

        await cleanup.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await store.Called.Task.WaitAsync(timeout.Token);
        await Task.Delay(50, timeout.Token);

        Assert.False(cleanup.ExecuteTask!.IsCompleted);
        await cleanup.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheCleanup_EndsQuietly_WhenDisposedWithoutAStop()
    {
        // A host that disposes without a stop fails every BackgroundService whose task does not run to
        // completion: it logs a critical error and stops the host.
        var store = new FailingCleanupStore(new InMemoryJobStore());
        var cleanup = new AgentCleanup(store, null, TimeProvider.System, NullLogger<AgentCleanup>.Instance);
        await cleanup.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await store.Called.Task.WaitAsync(timeout.Token);

        cleanup.Dispose();
        await cleanup.ExecuteTask!.WaitAsync(timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        Assert.True(cleanup.ExecuteTask.IsCompletedSuccessfully, $"the cleanup ended {cleanup.ExecuteTask.Status}");
    }

    private static Task ReportSuccessAsync(AgentTestHost host, OrphanAttempt attempt)
        => host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output).AsTask();

    private static NewControl Control(ControlVerb verb) => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = ControlScopeKind.Level,
        ScopeKey = "global",
        ScopeValue = "*",
        Verb = verb,
        Actor = "alice",
        Reason = "incident",
    };

    /// <summary>Random run identities, with a hook that runs after the run start read the controls.</summary>
    private sealed class RacingEntropy : IAgentEntropy
    {
        public Func<Task> BeforeRootSlot { get; set; } = () => Task.CompletedTask;

        public Guid NewRunId() => Guid.NewGuid();

        public Guid NewRootSlotId()
        {
            BeforeRootSlot().GetAwaiter().GetResult();
            return Guid.NewGuid();
        }

        public byte[] NewRunKey() => RandomNumberGenerator.GetBytes(32);

        public Guid NewSignalId() => Guid.NewGuid();
    }

    /// <summary>A clock whose wall time and elapsed time a test sets apart, as a wall clock that steps would.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        public DateTimeOffset Wall { get; set; }

        public TimeSpan Elapsed { get; set; }

        public override DateTimeOffset GetUtcNow() => Wall;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;
    }

    /// <summary>A control store whose first full read of the controls waits for the test after it has read them.</summary>
    private sealed class SlowReadStore(InMemoryJobStore inner) : IAgentControlStore
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadControlsAsync(cancellationToken);
            if (Reading.TrySetResult())
            {
                await Release.Task;
            }
            return read;
        }

        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);
    }

    private sealed class AfterStartStore(InMemoryJobStore inner)
        : DelegatingJobStore(inner), IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore, IRunContinuationStore,
        IAgentRunSummaryStore
    {
        public ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
            IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WriteRunSummariesAsync(writes, now, cancellationToken);

        public ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => inner.ReadRunMembersAsync(runIds, cancellationToken);

        public ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
            => inner.ReadMembersAsync(jobIds, cancellationToken);

        public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => inner.MarkRunsDirtyAsync(runIds, cancellationToken);

        public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => inner.MarkRunsStaleAsync(runIds, cancellationToken);

        public ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.SetAsideRunSummaryAsync(runId, now, cancellationToken);

        public ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
            int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
            => inner.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken);

        public ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
            DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);

        public ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
            => inner.ListRunSummariesAsync(query, cancellationToken);

        public ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => inner.CountRunSummariesAsync(filter, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
            RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => inner.CountRunSummaryGroupsAsync(filter, limit, cancellationToken);

        public ValueTask<BudgetReserveResult> ReserveAsync(
            BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ReserveAsync(reservation, now, transaction, cancellationToken);

        public ValueTask<BudgetCloseResult> SettleAsync(
            Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.SettleAsync(reservationId, actual, transaction, cancellationToken);

        public ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(reservationId, transaction, cancellationToken);

        public ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => inner.ReclaimAsync(now, limit, cancellationToken);

        public ValueTask<BudgetSetResult> SetBudgetAsync(
            NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.SetBudgetAsync(budget, job, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
            => inner.GetBudgetsAsync(budgetKeys, cancellationToken);

        public ValueTask<GovernanceWriteResult> RecordDecisionAsync(
            GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.RecordDecisionAsync(decision, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
            IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(GovernanceRecordQuery query, CancellationToken cancellationToken = default)
            => inner.ListGovernanceRecordsAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
            Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
            => inner.ListOpenDispatchesAsync(executionId, after, limit, cancellationToken);

        public ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
            GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.PlaceGovernanceHoldAsync(hold, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
            Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ReleaseGovernanceHoldAsync(holdId, actor, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
            => inner.GetGovernanceHoldAsync(holdId, cancellationToken);

        public ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
            => inner.PurgeGovernanceRecordsAsync(cutoff, maxRecords, cancellationToken);

        public ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
            => inner.ClaimGovernanceExportAsync(request, cancellationToken);

        public ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
            string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.ReportGovernanceExportAsync(exporterId, workerId, exportedThrough, now, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
            => inner.ListGovernanceExportersAsync(cancellationToken);

        public ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
            => inner.RemoveGovernanceExporterAsync(exporterId, cancellationToken);

        public bool Started { get; private set; }

        public bool EpochFails { get; init; }

        public Func<Task>? AfterControlsRead { get; set; }

        public Func<Task>? AfterMark { get; init; }

        public bool CleansUpAfterApply { get; init; }

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var started = await inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);
            Started = true;
            return started;
        }

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default)
            => Started && EpochFails ? throw new TimeoutException("The database did not answer.") : inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => inner.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.GetRunAttributesAsync(workflowId, cancellationToken);

        public ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
            RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ContinueRunAsync(continuation, now, transaction, cancellationToken);

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => inner.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => inner.GetStateBlobAsync(workflowId, address, cancellationToken);

        public ValueTask<SignalPostResult> PostSignalAsync(
            SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.PostSignalAsync(signal, now, transaction, cancellationToken);

        public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.DecideAsync(request, now, cancellationToken);

        public ValueTask<WaitDecision> HoldAsync(
            ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.HoldAsync(request, now, transaction, cancellationToken);

        public ValueTask<SignalDenyResult> DenySignalAsync(
            Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => inner.DenySignalAsync(workflowId, slotId, signalId, now, transaction, cancellationToken);

        public ValueTask<int> ExpireSignalsAsync(
            Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => inner.ExpireSignalsAsync(runId, waitKey, throughSequence, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
            Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
            => inner.FindControlHoldsAsync(controlId, now, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.ListSignalsAsync(workflowId, cancellationToken);

        public ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
            => inner.ListRunSignalsAsync(runId, waitKey, cancellationToken);

        public ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.ListHoldsAsync(workflowId, cancellationToken);

        public async ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var applied = await inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);
            if (CleansUpAfterApply)
            {
                await inner.DeleteOrphanedControlsAsync(cancellationToken);
            }
            return applied;
        }

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadControlsAsync(cancellationToken);
            if (Started && AfterControlsRead is { } after)
            {
                AfterControlsRead = null;
                await after();
            }
            return read;
        }

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var marked = await inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);
            if (AfterMark is { } after)
            {
                await after();
            }
            return marked;
        }

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);
    }

    /// <summary>A store that runs <paramref name="pause"/> at its first page read, or at the first of key <paramref name="key"/> when it is set.</summary>
    private sealed class PausingPageReadStore(InMemoryJobStore inner, Func<Task> pause, string? key = null)
        : DelegatingJobStore(inner), IJobStore, IAgentControlStore, IRunIndexStore
    {
        private bool _paused;

        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default) => inner.ReadControlsAsync(cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string pageKey, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
        {
            var page = await inner.FindRunsAsync(pageKey, value, after, limit, cancellationToken);
            if (!_paused && (key is null || key == pageKey))
            {
                _paused = true;
                await pause();
            }
            return page;
        }

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.GetRunAttributesAsync(workflowId, cancellationToken);
    }

    /// <summary>A store that runs <paramref name="beforeWake"/> before each wake that a drain sweep writes.</summary>
    private sealed class PassingWakeStore(InMemoryJobStore inner, Func<Task> beforeWake)
        : DelegatingJobStore(inner), IJobStore, IAgentControlStore, IRunIndexStore
    {
        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default) => inner.ReadControlsAsync(cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);

        public async ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            await beforeWake();
            return await inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);
        }

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string pageKey, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => inner.FindRunsAsync(pageKey, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.GetRunAttributesAsync(workflowId, cancellationToken);
    }

    /// <summary>
    /// A store whose first workflow mark that a cancel makes commits and then fails, as a sweep attempt that loses its
    /// database between the mark and the cancels of the workflow's slots would.
    /// </summary>
    private sealed class FailingAfterMarkStore(InMemoryJobStore inner)
        : DelegatingJobStore(inner), IJobStore, IAgentControlStore, IRunIndexStore
    {
        private bool _failed;

        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default) => inner.ReadControlsAsync(cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var marked = await inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);
            if (marked == ControlCancelResult.Cancelled && !_failed)
            {
                _failed = true;
                throw new TimeoutException("The database did not answer.");
            }
            return marked;
        }

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => inner.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.GetRunAttributesAsync(workflowId, cancellationToken);
    }

    /// <summary>Random identities, except that a run started by a client gets the greatest run id, so the run index pages it after its child runs.</summary>
    private sealed class LastRunIdEntropy : IAgentEntropy
    {
        public Guid NewRunId() => Guid.Parse("ffffffff-ffff-4fff-bfff-ffffffffffff");

        public Guid NewRootSlotId() => Guid.NewGuid();

        public byte[] NewRunKey() => RandomNumberGenerator.GetBytes(32);

        public Guid NewSignalId() => Guid.NewGuid();
    }

    /// <summary>A store whose cleanup of orphaned controls fails, as a database that is down would.</summary>
    private sealed class FailingCleanupStore(InMemoryJobStore inner) : DelegatingJobStore(inner), IAgentControlStore
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
        {
            Called.TrySetResult();
            throw new TimeoutException("The database did not answer.");
        }

        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default) => inner.ReadControlsAsync(cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => inner.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => inner.GetControlAsync(controlId, cancellationToken);
    }

    /// <summary>
    /// Starts a run of the approver in <paramref name="transaction"/>, as a start that read the controls before
    /// a cancel committed and wrote the run after the first sweep paged.
    /// </summary>
    private static async Task<Guid> StartRunAsync(AgentTestHost host, InMemoryTransaction transaction, AgentStartOptions options)
    {
        var runId = Guid.NewGuid();
        var runKey = new byte[32];
        var state = JsonSerializer.SerializeToUtf8Bytes(Forever, AgentTestJson.Default.ApprovalState);
        var seed = new AgentSeed(
            runId, "approver", 1, "default", "approver", null, null, options.Attributes,
            await host.Harness.Store.ReadControlEpochAsync(), host.Harness.Now, runKey, StateAddress.Of(runKey, state));
        var root = new NewJob(Guid.NewGuid(), AgentSlot.WireName, AgentSlot.Payload(null, JsonSerializer.SerializeToUtf8Bytes(seed, AgentJson.Default.AgentSeed)), "default", host.Harness.Now)
        {
            Tags = AgentRuns.Tags(seed),
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await host.Harness.Store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Name = "approver", Members = [root] }, host.Harness.Now, seed.Input.Bytes, state,
            AgentRuns.IndexRows(seed), transaction: transaction));
        return runId;
    }
}
