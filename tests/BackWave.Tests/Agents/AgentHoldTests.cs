using System.Data.Common;
using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests.Agents;

public sealed class AgentHoldTests
{
    private static readonly ApprovalState Forever = new("forever", null);

    private static readonly string[] ThreeTicks = ["tick 0", "tick 1", "tick 2"];

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    [Fact]
    public async Task ADisable_PausesTheRunAtItsNextNodeStart_AndALiftResumesItOnce()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        var paused = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, paused.Status);
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), paused.Wait);
        Assert.Equal(["tick 0"], host.Log.Notes);
        var hold = Assert.Single(await host.Harness.Store.ListHoldsAsync(runId));
        Assert.Equal((HoldReason.Paused, disable.ControlId), (hold.Reason, hold.ControlId));

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(disable.ControlId, "bob"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
        Assert.Equal(["Tick", "Tick", "Tick"], run.History.Select(h => h.Node));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALift_ResumesTheRunOnce_WhetherItCommitsBeforeOrAfterTheHoldIsWritten(bool liftFirst)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var store = new HookedHoldStore(host.Harness.Store)
        {
            AroundHold = async hold =>
            {
                if (liftFirst)
                {
                    await host.Harness.Store.LiftControlAsync(disable.ControlId, "bob", null, host.Harness.Now);
                    return await hold();
                }
                var held = await hold();
                await host.Operator.LiftControlAsync(disable.ControlId, "bob");
                return held;
            },
        };

        var attempt = await host.RunAttemptWithoutOutcomeAsync("w1", store: store);
        await ReportSuccessAsync(host, attempt);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
        Assert.Single(await host.Harness.Store.ListHoldsAsync(runId));
    }

    [Fact]
    public async Task ARetryOfASlotThatHeld_ReadsItsHoldBack_AndResumesWhenTheLiftCameFirst()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var store = new HookedHoldStore(host.Harness.Store)
        {
            AroundHold = async hold =>
            {
                await host.Harness.Store.LiftControlAsync(disable.ControlId, "bob", null, host.Harness.Now);
                await hold();
                throw new TimeoutException("The worker died after the hold.");
            },
        };

        await Assert.ThrowsAsync<TimeoutException>(() => host.RunAttemptWithoutOutcomeAsync("w1", store: store));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task AHoldOnARetry_KeepsTheSuccessorAnEarlierAttemptAppendedWaiting_AndTheLiftResumesTheRunOnce(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var killed = await host.RunAttemptWithoutOutcomeAsync("w1");
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        var slots = await host.SlotsAsync(runId);
        Assert.Equal(2, slots.Count);
        var successor = Assert.Single(slots, s => s.JobId != killed.Job.JobId);
        Assert.Equal((JobState.Scheduled, 0), (successor.State, successor.Attempt));
        Assert.Equal(successor.JobId, Assert.Single(await host.Harness.Store.ListHoldsAsync(runId)).SuccessorJobId);
        Assert.Equal(verb == ControlVerb.Disable ? AgentWaitReason.Paused : AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal(["tick 0"], host.Log.Notes);

        var ended = verb == ControlVerb.Disable
            ? await host.Operator.LiftControlAsync(control.ControlId, "bob")
            : await host.Operator.ReleaseQuarantineAsync(control.ControlId, "carol");
        Assert.Equal(ControlLiftResult.Lifted, ended);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Tick", "Tick", "Tick"], run.History.Select(h => h.Node));
        Assert.Equal(["tick 0", .. ThreeTicks], host.Log.Notes);
    }

    [Fact]
    public async Task ADisableBeforeARetryOfAForkThatAppendedItsBranches_FailsNoBranch_AndTheLiftForksTheRunOnce()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await ReportSuccessAsync(host, await host.RunAttemptWithoutOutcomeAsync("w1"));
        await host.RunAttemptWithoutOutcomeAsync("w2");
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        Assert.DoesNotContain(await host.SlotsAsync(runId), s => s.State == JobState.DeadLettered);
        Assert.Empty(host.Log.Runs);
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AForkAttemptThatAppendsItsBranchesAfterADisableReachedTheRetry_RunsNoBranch_AndTheLiftForksTheRunOnce()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await ReportSuccessAsync(host, await host.RunAttemptWithoutOutcomeAsync("w1"));
        AgentControl? disable = null;
        var zombie = new HookedHoldStore(host.Harness.Store)
        {
            AroundAppend = async append =>
            {
                disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
                await host.DrainAsync();
                return await append();
            },
        };
        await host.RunAttemptWithoutOutcomeAsync("w2", store: zombie);

        await host.DrainAsync();

        Assert.DoesNotContain(await host.SlotsAsync(runId), s => s.State == JobState.DeadLettered);
        Assert.Empty(host.Log.Runs);
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await host.Operator.LiftControlAsync(disable!.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AHoldOnARetryOfADelay_ThatKeptTheSuccessorDueAtItsEnd_WaitsOnTheSameDelayAfterTheLift()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        var delay = new AgentWait(AgentWaitReason.Delay, host.Harness.Now + SleeperAgent.Nap);
        await ReportSuccessAsync(host, await host.RunAttemptWithoutOutcomeAsync("w1"));
        await host.RunAttemptWithoutOutcomeAsync("w2");
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(delay, (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));

        await host.Harness.AdvanceAsync(SleeperAgent.Nap);

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep", "Wake"], host.Log.Runs.Select(r => r.Node));
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task AHoldOnARetryOfAWaitingSlotThatClaimedASignal_RunsNoNode_AndTheLiftDeliversTheSignal(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ann"), "ann"));
        await host.RunAttemptWithoutOutcomeAsync("w1");
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        Assert.Equal(verb == ControlVerb.Disable ? AgentWaitReason.Paused : AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal(["ann"], host.Log.Notes);

        var ended = verb == ControlVerb.Disable
            ? await host.Operator.LiftControlAsync(control.ControlId, "bob")
            : await host.Operator.ReleaseQuarantineAsync(control.ControlId, "carol");
        Assert.Equal(ControlLiftResult.Lifted, ended);
        await host.DrainAsync();
        Assert.Equal(["ann", "ann"], host.Log.Notes);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ben"), "ben"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["ann", "ann", "ben"], host.Log.Notes);
        var signals = await host.Harness.Store.ListSignalsAsync(runId);
        Assert.Equal([run.History[^2].ExecutionId, run.History[^1].ExecutionId], signals.Select(s => s.ConsumedBy));
    }

    [Fact]
    public async Task AHoldOnARetryOfAWaitingSlotThatTimedOut_RunsNoNode_AndTheLiftDeliversTheTimeout()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("flaky", null));
        await host.Harness.RunDueAsync();
        await host.Harness.AdvanceAsync(ApproverAgent.Patience);
        Assert.Equal(["flaked"], host.Log.Notes);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        await host.DrainAsync();

        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Equal(["flaked"], host.Log.Notes);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["flaked", "timed out"], host.Log.Notes);
    }

    [Fact]
    public async Task AStaleAttemptOfAWaitingSlotWhoseRetryClaimedASignal_RunsNoNodeWhenItReadsAHold()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ann"), "ann"));
        AgentControl? disable = null;

        var stale = await Record.ExceptionAsync(() => host.RunAttemptWithoutOutcomeAsync("w1", afterClaim: async _ =>
        {
            await host.Harness.AdvanceAsync(AgentTestHost.LeaseDuration + TimeSpan.FromMinutes(1));
            disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        }));

        Assert.Equal(["ann"], host.Log.Notes);
        Assert.IsType<InvalidOperationException>(stale);
        await host.DrainAsync();
        var held = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal((AgentWaitReason.Paused, (DateTimeOffset?)null), (held.Reason, held.Until));

        await host.Operator.LiftControlAsync(disable!.ControlId, "bob");
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ben"), "ben"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["ann", "ben"], host.Log.Notes);
    }

    [Fact]
    public async Task AStaleAttemptThatHoldsWhileItsRetryRunsTheNode_LeavesTheClaimWithTheRetry()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 2));
        await host.DrainAsync();
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ann"), "ann"));
        OrphanAttempt? retry = null;
        AgentControl? disable = null;

        var stale = await Record.ExceptionAsync(() => host.RunAttemptWithoutOutcomeAsync("w1", afterClaim: async slot =>
        {
            var lapsed = host.Harness.Now + AgentTestHost.LeaseDuration + TimeSpan.FromMinutes(1);
            await host.Harness.Store.ExpireLeasesAsync(lapsed, 1, ["default"], Core.RetryPolicy.Default.ToDisposition());
            var retryAt = (await host.Harness.Store.GetJobAsync(slot.JobId))!.DueTime;
            retry = await host.RunAttemptWithoutOutcomeAsync("w2", new ManualClock { Now = retryAt }, claimAt: retryAt);
            disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        }));
        await ReportSuccessAsync(host, retry!);

        Assert.Equal(["ann"], host.Log.Notes);
        await host.Operator.LiftControlAsync(disable!.ControlId, "bob");
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "ben"), "ben"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["ann", "ben"], host.Log.Notes);
        Assert.IsType<InvalidOperationException>(stale);
    }

    [Fact]
    public async Task AWakeThatFindsTheRunStillHeld_HoldsItAgainWithOneMoreSlot_AndNothingElse()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        var before = await host.SlotsAsync(runId);
        var held = before.Single(s => !s.State.IsTerminal());

        await host.Harness.Store.RescheduleAsync(held.JobId, host.Harness.Now, "someone", host.Harness.Now);
        await host.DrainAsync();

        var after = await host.SlotsAsync(runId);
        Assert.Equal(before.Count + 1, after.Count);
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Equal(["tick 0"], host.Log.Notes);
        Assert.Equal(2, (await host.Harness.Store.ListHoldsAsync(runId)).Count);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task EndControl_EndsADisableOrAQuarantine_WithoutTheCallerNamingTheVerb_AndTheRunResumes(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.EndControlAsync(control.ControlId, "carol"));
        Assert.Equal(ControlLiftResult.AlreadyLifted, await host.Operator.EndControlAsync(control.ControlId, "carol"));
        Assert.Equal(ControlLiftResult.NotFound, await host.Operator.EndControlAsync(Guid.NewGuid(), "carol"));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task EndControl_OfAQuarantine_AsksTheReleaseGate_AndOfARevoke_Throws()
    {
        var host = new AgentTestHost(gates: g =>
        {
            AgentTestHost.AllowEverything(g);
            g.AuthorizeRelease = (_, _) => ValueTask.FromResult(false);
        });
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        var revoke = await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Run(runId)));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.Operator.EndControlAsync(quarantine.ControlId, "carol").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Operator.EndControlAsync(revoke.ControlId, "carol").AsTask());
    }

    [Fact]
    public async Task AQuarantinedWaitingRun_HoldsAPostedSignal_AndTakesItAfterTheRelease()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));

        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "alice"));
        await host.DrainAsync();

        var frozen = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, frozen.Status);
        Assert.Equal(new AgentWait(AgentWaitReason.Quarantined, null), frozen.Wait);
        Assert.Null(Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).ConsumedBy);
        Assert.Empty(host.Log.Notes);

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol"));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["approved by alice"], host.Log.Notes);
        Assert.Equal(run.History[^1].ExecutionId, Assert.Single(await host.Harness.Store.ListSignalsAsync(runId)).ConsumedBy);
    }

    [Fact]
    public async Task ThreeSignalsPostedDuringAQuarantine_AreTakenInOrderAfterTheRelease_AndOnlyTheFirstSpendsASlot()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 3));
        await host.DrainAsync();
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        var waiting = (await host.SlotsAsync(runId)).Count;

        foreach (var sender in new[] { "ann", "ben", "cat" })
        {
            Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, sender), sender));
            await host.DrainAsync();
        }

        Assert.Equal(waiting + 1, (await host.SlotsAsync(runId)).Count);
        Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Empty(host.Log.Notes);

        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["ann", "ben", "cat"], host.Log.Notes);
    }

    [Fact]
    public async Task AReleaseWithoutTheReleasePermission_IsDenied_AndTheRunStaysHeld()
    {
        var host = new AgentTestHost(gates: gates =>
        {
            AgentTestHost.AllowEverything(gates);
            gates.AuthorizeRelease = null;
        });
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "mallory"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.LiftControlAsync(quarantine.ControlId, "mallory"));
        await host.DrainAsync();

        Assert.Equal(new AgentWait(AgentWaitReason.Quarantined, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Empty(host.Log.Notes);
        Assert.Null((await host.Harness.Store.GetControlAsync(quarantine.ControlId))!.LiftedAt);
    }

    [Fact]
    public async Task ARelease_IsAskedOfItsOwnGate_WithTheRequest_AndEndsOnlyAQuarantine()
    {
        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(gates: gates =>
        {
            AgentTestHost.AllowEverything(gates);
            gates.AuthorizeRelease = (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(request is AgentOperatorRequest.Release { Actor: "carol" });
            };
        });
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Global));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "mallory"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.ReleaseQuarantineAsync(disable.ControlId, "carol"));
        Assert.Equal(ControlLiftResult.NotFound, await host.Operator.ReleaseQuarantineAsync(Guid.NewGuid(), "carol"));
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol"));
        Assert.Equal(ControlLiftResult.AlreadyLifted, await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol"));

        var first = Assert.IsType<AgentOperatorRequest.Release>(asked[0]);
        Assert.Equal((quarantine.ControlId, quarantine, "mallory"), (first.ControlId, first.Control, first.Actor));
        Assert.Equal([disable.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Fact]
    public async Task APurgeDuringAHold_DeletesNoRowOfTheRun()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        var slots = (await host.SlotsAsync(runId)).Count;

        Assert.Equal(0, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddYears(10), maxJobs: 1_000));

        Assert.Equal(slots, (await host.SlotsAsync(runId)).Count);
        Assert.Single(await host.Harness.Store.ListHoldsAsync(runId));
        Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
    }

    [Fact]
    public async Task AGlobalDisable_StopsEveryStart_AndHoldsEveryRunningRunAtItsNextNodeStart()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var acme = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("acme"));
        var globex = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("globex"));
        await host.Harness.RunDueAsync();

        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));
        var refused = await Assert.ThrowsAsync<AgentStartRefusedException>(
            async () => await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2), Tenant("initech")));
        await host.DrainAsync();

        Assert.Equal(AgentControlMode.Disable, refused.Decision.Mode);
        Assert.Empty(await host.Harness.Store.FindRunsAsync("tenant", "initech", null, 10));
        foreach (var run in new[] { acme, globex })
        {
            Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(run))!.Wait);
        }
        Assert.Equal(["tick 0", "tick 0"], host.Log.Notes);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(acme))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(globex))!.Status);
        Assert.Equal(6, host.Log.Notes.Count);
    }

    [Fact]
    public async Task AnExecutionDisable_HoldsThatExecution_ThroughEveryWake_UntilItIsLifted()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        var secondTick = LineageIds.Derive(LineageIds.Derive(entropy.RootSlotId, LineageIds.Next), LineageIds.Next);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(secondTick)) with { RunId = runId });
        await host.DrainAsync();
        Assert.Equal(["tick 0"], host.Log.Notes);

        for (var wake = 0; wake < 2; wake++)
        {
            var held = (await host.SlotsAsync(runId)).Single(s => !s.State.IsTerminal());
            await host.Harness.Store.RescheduleAsync(held.JobId, host.Harness.Now, "someone", host.Harness.Now);
            await host.DrainAsync();
        }

        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        Assert.Equal(["tick 0"], host.Log.Notes);
        Assert.Equal(3, (await host.Harness.Store.ListHoldsAsync(runId)).Count);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task ALiftOrARelease_ResumesTheHeldRuns_FromItsSweep_EvenWhenTheOperatorCannotScanTheHolds(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runs = new[]
        {
            await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2)),
            await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2)),
        };
        await host.Harness.RunDueAsync();
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Global));
        await host.DrainAsync();
        var store = new HookedHoldStore(host.Harness.Store) { FailHoldScans = true };
        var @operator = new BackWaveOperator(store, host.Harness.Client.Clock).Agents(host.Services);

        var lifted = verb == ControlVerb.Quarantine
            ? await @operator.ReleaseQuarantineAsync(control.ControlId, "bob")
            : await @operator.LiftControlAsync(control.ControlId, "bob");
        await host.DrainAsync();

        Assert.Equal(ControlLiftResult.Lifted, lifted);
        foreach (var run in runs)
        {
            Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(run))!.Status);
        }
        Assert.Equal(6, host.Log.Notes.Count);
    }

    [Fact]
    public async Task ALiftOfAGlobalDisable_ResumesEveryHeldRun_PastOnePageOfHolds()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runs = new List<Guid>();
        for (var i = 0; i < 150; i++)
        {
            runs.Add(await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 1)));
        }
        await host.Harness.RunDueAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));
        await host.DrainAsync();
        Assert.Equal(150, (await host.Harness.Store.FindControlHoldsAsync(disable.ControlId, host.Harness.Now, null, 1_000)).Count);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        foreach (var run in runs)
        {
            Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(run))!.Status);
        }
        Assert.Equal(300, host.Log.Notes.Count);
    }

    [Theory]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    public async Task ARunWaitingForASignal_ReadsHeld_AsSoonAsAControlHoldsIt(ControlVerb verb, AgentWaitReason reason)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var signal = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(AgentWaitReason.Signal, signal.Reason);

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, run.Status);
        Assert.Equal(signal with { Reason = reason, Until = null }, run.Wait);
    }

    [Fact]
    public async Task AnExecutionCancel_OnTheSlotThatHoldsAQuarantinedRun_CancelsTheRun()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        var holding = Assert.Single(await host.Harness.Store.ListHoldsAsync(runId)).DecidingSlotId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(holding)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0"], host.Log.Notes);
    }

    [Fact]
    public async Task AnExecutionCancel_OnAnEndedNodeWhoseRunWaitsOnADelay_LeavesTheRunGoingOn()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var ended = (await host.Agents.GetRunAsync(runId))!.History[0].ExecutionId;
        Assert.Equal(AgentWaitReason.Delay, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(ended)));
        Assert.Equal(AgentControlMode.Proceed, (await host.Operator.ExplainAsync(runId))!.Mode);
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentWaitReason.Delay, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
    }

    [Fact]
    public async Task AnExecutionCancel_OnAnEndedNodeWhoseRunWaitsOnASignal_LeavesTheRunGoingOn()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var ended = (await host.Agents.GetRunAsync(runId))!.History[0].ExecutionId;
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(ended)));
        Assert.Equal(AgentControlMode.Proceed, (await host.Operator.ExplainAsync(runId))!.Mode);
        await host.DrainAsync();

        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "alice"));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["approved by alice"], host.Log.Notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisableAndAQuarantine_HoldTheRunUntilBothEnd_InEitherOrder(bool releaseFirst)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
        var slots = (await host.SlotsAsync(runId)).Count;

        if (releaseFirst)
        {
            await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol");
            await host.DrainAsync();
            Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
            Assert.Equal(slots + 1, (await host.SlotsAsync(runId)).Count);
            await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        }
        else
        {
            await host.Operator.LiftControlAsync(disable.ControlId, "bob");
            await host.DrainAsync();
            Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
            Assert.Equal(slots, (await host.SlotsAsync(runId)).Count);
            await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol");
        }
        Assert.Equal(["tick 0"], host.Log.Notes);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(ThreeTicks, host.Log.Notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelWhileTheRunIsHeld_EndsItCancelled_AndALaterReleaseRunsNothing(bool global)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var quarantine = await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, global ? AgentControlScope.Global : AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);

        await host.Operator.ReleaseQuarantineAsync(quarantine.ControlId, "carol");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0"], host.Log.Notes);
    }

    [Fact]
    public async Task ARunDrainWhileTheRunIsHeld_KeepsItPaused_AndEndsItDrainedAfterTheLift()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
        await host.Harness.RunDueAsync();
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        await host.DrainAsync();
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["tick 0"], host.Log.Notes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_WaitsUntilItsDueTime_WhenTheDrainEndsFirst(bool disableFirst)
    {
        var (host, runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst);

        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.DrainAsync();
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, delay), (run.Status, run.Wait));
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));

        await host.Harness.AdvanceAsync(delay.Until!.Value - host.Harness.Now);

        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Runs.Select(r => r.Node));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_EndsDrained_WhenTheDisableEndsFirst(bool disableFirst)
    {
        var (host, runId, _, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.Harness.AdvanceAsync(SleeperAgent.Nap);

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));
    }

    [Fact]
    public async Task AnExecutionDrainOnADelayedSlotThatAWakeReachedEarly_EndsTheRunWithoutWaitingOutTheDelay()
    {
        var (host, runId, _, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst: true);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        Assert.Equal(AgentControlSweep.WireName, (await host.RunAttemptWithoutOutcomeAsync("sweeper")).Job.WireName);
        var woken = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(woken.JobId)));

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(new AgentDrainStatus(0), await host.Operator.DrainStatusAsync(AgentControlScope.Execution(woken.JobId)));
        Assert.Equal(["Sleep"], host.Log.Runs.Select(r => r.Node));
    }

    [Fact]
    public async Task ARerunOfADelayedSlotThatAWakeReachedEarly_RunsTheNodeAtItsDueTime_AsTheRerun()
    {
        var (host, runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst: true);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        Assert.Equal(AgentControlSweep.WireName, (await host.RunAttemptWithoutOutcomeAsync("sweeper")).Job.WireName);
        var woken = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        var rerun = await host.Operator.RerunAsync(woken.JobId, "alice", "stuck");
        Assert.Equal(AgentRerunOutcome.Requested, rerun.Outcome);

        await host.DrainAsync();

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, delay), (waiting.Status, waiting.Wait));
        Assert.Empty(await RerunsResolvedAsync(host, runId));

        await host.Harness.AdvanceAsync(delay.Until!.Value - host.Harness.Now);

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], host.Log.Runs.Select(r => r.Node));
        Assert.Equal(("Wake", woken.JobId), (run.History[^1].Node, run.History[^1].RerunOf));
        Assert.Equal(3, run.Totals.NodeExecutions);
        var resolved = Assert.Single(await RerunsResolvedAsync(host, runId));
        Assert.Equal((rerun.RerunId, "ran"), (resolved.Record.ExecutionId, resolved.Record.ReasonCode));
        Assert.Equal(delay.Until, resolved.RecordedAt);
    }

    [Fact]
    public async Task TheRerunCap_CountsTheRerunThatADelayReleasedAgainCarries()
    {
        var (host, runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst: true, maxReruns: 1);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        Assert.Equal(AgentControlSweep.WireName, (await host.RunAttemptWithoutOutcomeAsync("sweeper")).Job.WireName);
        var woken = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        var rerun = await host.Operator.RerunAsync(woken.JobId, "alice", "stuck");
        await host.DrainAsync();
        var released = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, delay.Until!.Value)));
        Assert.Equal(LineageIds.Derive(rerun.RerunId!.Value, LineageIds.Next), released.JobId);

        var refused = await host.Operator.RerunAsync(released.JobId, "alice", "stuck again");

        Assert.Equal(AgentRerunOutcome.LimitReached, refused.Outcome);
        Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task TheRerunCap_CountsARerunThatAControlHeldBeforeItReleasedTheDelayAgain()
    {
        var (host, runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(disableFirst: true, maxReruns: 1);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        Assert.Equal(AgentControlSweep.WireName, (await host.RunAttemptWithoutOutcomeAsync("sweeper")).Job.WireName);
        var woken = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        var again = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var rerun = await host.Operator.RerunAsync(woken.JobId, "alice", "stuck");
        await host.DrainAsync();
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        await host.Operator.LiftControlAsync(again.ControlId, "bob");
        await host.DrainAsync();
        var released = Assert.Single(await host.Harness.Store.ClaimAsync(
            new ClaimRequest("killed-worker", ["default"], 1, AgentTestHost.LeaseDuration, delay.Until!.Value)));
        Assert.Equal(LineageIds.Derive(LineageIds.Derive(rerun.RerunId!.Value, LineageIds.Next), LineageIds.Next), released.JobId);

        var refused = await host.Operator.RerunAsync(released.JobId, "alice", "stuck again");

        Assert.Equal(AgentRerunOutcome.LimitReached, refused.Outcome);
        Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    private static async Task<IReadOnlyList<GovernanceRecordRow>> RerunsResolvedAsync(AgentTestHost host, Guid runId)
        => await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.RerunResolved, Limit = 10 });

    /// <summary>
    /// A run that waits on its delay, with a run Disable and a run Drain applied in the order
    /// <paramref name="disableFirst"/> names, after the Drain's sweep woke the delay into the Disable's hold.
    /// </summary>
    private static async Task<(AgentTestHost Host, Guid RunId, AgentWait Delay, AgentControl Disable, AgentControl Drain)> DelayWokenUnderADisableAsync(
        bool disableFirst, int? maxReruns = null)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, maxReruns: maxReruns);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        var delay = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(AgentWaitReason.Delay, delay.Reason);

        var verbs = disableFirst ? new[] { ControlVerb.Disable, ControlVerb.Drain } : [ControlVerb.Drain, ControlVerb.Disable];
        var applied = new Dictionary<ControlVerb, AgentControl>();
        foreach (var verb in verbs)
        {
            applied[verb] = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        }
        await host.DrainAsync();
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        return (host, runId, delay, applied[ControlVerb.Disable], applied[ControlVerb.Drain]);
    }

    [Fact]
    public async Task TheOperator_RefusesAStoreWithoutASignalInbox_BeforeItLiftsAnything()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Global));
        var store = new ControlsOnlyStore(host.Harness.Store);

        var refused = Assert.Throws<InvalidOperationException>(() => new BackWaveOperator(store, host.Harness.Client.Clock).Agents(host.Services));

        Assert.Contains(nameof(ISignalInboxStore), refused.Message);
        Assert.Null((await host.Harness.Store.GetControlAsync(disable.ControlId))!.LiftedAt);
    }

    private static Task ReportSuccessAsync(AgentTestHost host, OrphanAttempt attempt)
        => host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output).AsTask();

    /// <summary>A store that keeps controls but no signal inbox.</summary>
    private sealed class ControlsOnlyStore(InMemoryJobStore inner) : DelegatingJobStore(inner), IAgentControlStore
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

    /// <summary>
    /// The In-Memory store, with a hook around every control hold, so a test can commit a lift on either side of it,
    /// a hook around every signal post, so a test can end a wait between an answer's checks and its post,
    /// a hook around every signal expiry, so a test can fail it or open a later round of an approval just before it,
    /// a hook around every append, so a test can run a retry before a stale attempt appends, a hook around every run
    /// continuation, so a test can kill a roll-over on either side of its commit, a hook around every budget set,
    /// so a test can commit a roll-over between the operator's read of the run and its set, a hook around every cancel
    /// mark, so a test can commit a roll-over between a sweep's read of the run's segments and its mark, a hook around
    /// every wait decision, so a test can commit a control just after a claim, a switch that fails every scan for the
    /// holds of a control, counts of the run member reads, the members read by id, and the summary writes it serves,
    /// a map over every member it reads by id and a set of job ids it reads as absent, so a test can corrupt or purge
    /// one run's slots, a store call it fails when the call serves a named run, a hook after every member read, so a
    /// test can end a slot between a refresher's reads and its write, and a hook after every run summary claim, so a
    /// test can take time or run another host's pass between a claim and its writes.
    /// </summary>
    internal sealed class HookedHoldStore(InMemoryJobStore inner)
        : DelegatingJobStore(inner), IJobStore, IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore, IRunContinuationStore,
        IAgentRunSummaryStore
    {
        public ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
            IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCalls);
            FailWhen(nameof(WriteRunSummariesAsync), writes.Select(write => write.Summary.RunId));
            return inner.WriteRunSummariesAsync(writes, now, cancellationToken);
        }

        public (string Call, Guid RunId)? Fails { get; init; }

        private void FailWhen(string call, IEnumerable<Guid> runIds)
        {
            if (Fails is { } fails && fails.Call == call && runIds.Contains(fails.RunId))
            {
                throw new InvalidOperationException($"The store failed {call} for run {fails.RunId}.");
            }
        }

        public int WriteCalls => _writeCalls;

        private int _writeCalls;

        public Func<MemberRead, MemberRead>? MapMember { get; init; }

        public IReadOnlySet<Guid> Purged { get; init; } = new HashSet<Guid>();

        public int ReadRunMembersCalls => _readRunMembersCalls;

        public int ReadMembersCalls => _readMembersCalls;

        public int MembersReadById => _membersReadById;

        private int _readRunMembersCalls;

        private int _readMembersCalls;

        private int _membersReadById;

        public Func<ValueTask>? AfterReadMembers { get; set; }

        public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readRunMembersCalls);
            FailWhen(nameof(ReadRunMembersAsync), runIds);
            var members = await inner.ReadRunMembersAsync(runIds, cancellationToken);
            if (AfterReadMembers is { } hook)
            {
                await hook();
            }
            return members;
        }

        public async ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readMembersCalls);
            var members = (await inner.ReadMembersAsync(jobIds, cancellationToken)).Where(member => !Purged.Contains(member.Job.JobId)).ToList();
            FailWhen(nameof(ReadMembersAsync), members.Select(member => member.Job.WorkflowId!.Value));
            if (MapMember is { } map)
            {
                members = [.. members.Select(map)];
            }
            Interlocked.Add(ref _membersReadById, members.Count);
            if (AfterReadMembers is { } hook)
            {
                await hook();
            }
            return members;
        }

        public bool DropsMarks { get; init; }

        public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => DropsMarks ? ValueTask.CompletedTask : inner.MarkRunsDirtyAsync(runIds, cancellationToken);

        public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => inner.MarkRunsStaleAsync(runIds, cancellationToken);

        public ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.SetAsideRunSummaryAsync(runId, now, cancellationToken);

        public Func<int, DateTimeOffset, RunSummaryReconcileResult>? Reconcile { get; init; }

        public ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
            int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
            => Reconcile is { } reconcile
                ? ValueTask.FromResult(reconcile(limit, endedBefore))
                : inner.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken);

        public Func<DirtyRunSummaryQuery, IReadOnlyList<DirtyRunSummary>, ValueTask>? AfterClaim { get; set; }

        public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
            DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var claimed = await inner.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);
            if (AfterClaim is { } hook)
            {
                await hook(query, claimed);
            }
            return claimed;
        }

        public ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
            => inner.ListRunSummariesAsync(query, cancellationToken);

        public ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => inner.CountRunSummariesAsync(filter, limit, cancellationToken);

        /// <summary>The groups the grouped count returns for its limit, in place of the store's, when set.</summary>
        public Func<long, IReadOnlyList<RunSummaryGroupCount>>? GroupsOf { get; init; }

        public ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
            RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => GroupsOf is { } groups ? ValueTask.FromResult(groups(limit)) : inner.CountRunSummaryGroupsAsync(filter, limit, cancellationToken);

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

        public Func<Func<Task<BudgetSetResult>>, Task<BudgetSetResult>> AroundSetBudget { get; init; } = set => set();

        public async ValueTask<BudgetSetResult> SetBudgetAsync(
            NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => await AroundSetBudget(() => inner.SetBudgetAsync(budget, job, now, transaction, cancellationToken).AsTask());

        public ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
            => inner.GetBudgetsAsync(budgetKeys, cancellationToken);

        /// <summary>Whether the store says it enlists in a caller's transaction.</summary>
        public bool Transactional { get; init; } = true;

        public override bool SupportsTransactionalEnqueue => Transactional;

        public ValueTask<GovernanceWriteResult> RecordDecisionAsync(
            GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.RecordDecisionAsync(decision, now, transaction, cancellationToken);

        /// <summary>Whether a governance append honors a cancelled token, as a database driver does.</summary>
        public bool HonorsCancellation { get; init; }

        public ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
            IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (HonorsCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return inner.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);
        }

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

        public Func<Func<Task<WaitDecision>>, Task<WaitDecision>> AroundHold { get; init; } = hold => hold();

        public Func<Func<Task<WorkflowEnqueueResult>>, Task<WorkflowEnqueueResult>> AroundAppend { get; init; } = append => append();

        public Func<Func<Task<WaitDecision>>, Task<WaitDecision>> AroundDecide { get; init; } = decide => decide();

        public Func<Func<Task<SignalPostResult>>, Task<SignalPostResult>> AroundPost { get; init; } = post => post();

        public Func<Func<Task<int>>, Task<int>> AroundExpire { get; init; } = expire => expire();

        public new async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
            WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => await AroundAppend(() => inner.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken).AsTask());

        /// <summary>Fails every scan for the holds of a control, as a database that went down after the lift would.</summary>
        public bool FailHoldScans { get; init; }

        public async ValueTask<WaitDecision> HoldAsync(
            ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => await AroundHold(() => inner.HoldAsync(request, now, transaction, cancellationToken).AsTask());

        public ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
            Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
            => FailHoldScans
                ? throw new TimeoutException("The database did not answer.")
                : inner.FindControlHoldsAsync(controlId, now, after, limit, cancellationToken);

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => inner.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.GetRunAttributesAsync(workflowId, cancellationToken);

        public Func<Func<Task<WorkflowEnqueueResult>>, Task<WorkflowEnqueueResult>> AroundContinue { get; init; } = continue_ => continue_();

        public async ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
            RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => await AroundContinue(() => inner.ContinueRunAsync(continuation, now, transaction, cancellationToken).AsTask());

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => inner.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => inner.GetStateBlobAsync(workflowId, address, cancellationToken);

        public async ValueTask<SignalPostResult> PostSignalAsync(
            SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => await AroundPost(() => inner.PostSignalAsync(signal, now, transaction, cancellationToken).AsTask());

        public async ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
            => await AroundDecide(() => inner.DecideAsync(request, now, cancellationToken).AsTask());

        public ValueTask<SignalDenyResult> DenySignalAsync(
            Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => inner.DenySignalAsync(workflowId, slotId, signalId, now, transaction, cancellationToken);

        public async ValueTask<int> ExpireSignalsAsync(
            Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => await AroundExpire(() => inner.ExpireSignalsAsync(runId, waitKey, throughSequence, now, transaction, cancellationToken).AsTask());

        public ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.ListSignalsAsync(workflowId, cancellationToken);

        public ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
            => inner.ListRunSignalsAsync(runId, waitKey, cancellationToken);

        public ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => inner.ListHoldsAsync(workflowId, cancellationToken);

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

        public Func<Func<Task<ControlCancelResult>>, Task<ControlCancelResult>> AroundMark { get; init; } = mark => mark();

        public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => await AroundMark(() => inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken).AsTask());

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => inner.DeleteOrphanedControlsAsync(cancellationToken);
    }
}
