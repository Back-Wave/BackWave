using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentFanOutAndDelayTests
{
    private static readonly SurveyState Survey = new("", []);

    private static readonly (string, string?)[] SurveyPending = [("Search", "web"), ("Search", "docs"), ("Explode", "broken"), ("Merge", null)];

    [Fact]
    public async Task AThreeBranchFanOutWithOneFailedBranch_JoinsOneFailedAndTwoCompleted_AndTheRunContinues()
    {
        var host = new AgentTestHost(maxAttempts: 2);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);

        await host.Harness.RunDueAsync();
        Assert.Equal(AgentRunStatus.Running, (await host.Agents.GetRunAsync(runId))!.Status);

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(WorkflowStatus.Failed, (await host.Harness.Store.GetWorkflowAsync(runId))!.Status);
        var found = run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found;
        Assert.Equal(3, found.Count);
        Assert.StartsWith("broken: failed (The branch ended DeadLettered", found[0]);
        Assert.Equal(["docs: completed with docs result", "web: completed with web result"], found[1..]);
        Assert.Equal(
            [("Plan", null), ("Search", "web"), ("Search", "docs"), ("Explode", "broken"), ("Merge", null), ("Report", null)],
            run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(6, run.Totals.NodeExecutions);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Explode"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AFanOutOverTheBranchLimit_FailsTheRunAtOnce_WithoutARetry()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<TooWideAgent, RouteState>(new RouteState("start"));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal($"Node 'Spread' returned an invalid result. A fan-out runs 1 to {NodeResult<RouteState>.FanOut.MaxBranches} branches, not {NodeResult<RouteState>.FanOut.MaxBranches + 1}.", run.FailureReason);
        Assert.Single(host.Log.Runs);
        Assert.Equal(["Spread"], run.History.Select(h => h.Node));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("complete")]
    public async Task AFanOutWithABranchThatStartsNoNode_FailsTheRunAtOnce_WithoutARetry(string path)
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<MisroutedFanOutAgent, RouteState>(new RouteState(path));

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal(
            "Node 'Spread' returned an invalid result. Branch 'a' starts with no node. Start each branch with Next.<Node>(state).",
            run.FailureReason);
        Assert.Single(host.Log.Runs);
    }

    [Fact]
    public async Task WhileABranchWaitsToRetry_HistoryListsOnlyTheNodesThatRan_AndPendingTheRest()
    {
        var host = new AgentTestHost(maxAttempts: 2);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);

        await host.Harness.RunDueAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Running, run.Status);
        Assert.Equal([("Plan", null), ("Search", "web"), ("Search", "docs")], run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal([("Explode", "broken"), ("Merge", null)], run.Pending.Select(h => (h.Node, h.Branch)));
        Assert.Equal(3, run.Totals.NodeExecutions);

        await host.DrainAsync();

        var ended = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, ended.Status);
        Assert.Empty(ended.Pending);
    }

    [Fact]
    public async Task WhileAFanOutIsDue_PendingListsItsBranchesAndThenItsJoin_UnderTheIdsHistoryLaterShows()
    {
        var host = new AgentTestHost(maxAttempts: 2);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");

        var due = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal(AgentRunStatus.Running, due.Status);
        Assert.Equal(["Plan"], due.History.Select(h => h.Node));
        Assert.Equal(SurveyPending, due.Pending.Select(h => (h.Node, h.Branch)));
        await host.DrainAsync();
        var ended = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(due.Pending.Select(h => h.ExecutionId), ended.History.Skip(1).Take(SurveyPending.Length).Select(h => h.ExecutionId));
    }

    [Fact]
    public async Task WhileAFanOutIsHeld_PendingListsItsBranchesAndThenItsJoin()
    {
        var host = new AgentTestHost(maxAttempts: 2, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");
        var disable = await host.Operator.ApplyControlAsync(Disable(runId));
        await host.DrainAsync();

        var held = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), held.Wait);
        Assert.Equal(["Plan"], held.History.Select(h => h.Node));
        Assert.Equal(SurveyPending, held.Pending.Select(h => (h.Node, h.Branch)));
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        var ended = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, ended.Status);
        Assert.Equal(held.Pending.Where(h => h.Branch is not null).Select(h => h.ExecutionId), ended.History.Where(h => h.Branch is not null).Select(h => h.ExecutionId));
    }

    [Fact]
    public async Task WhileADelayIsHeld_PendingListsTheNodeAfterIt()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));
        await RunWithOutcomeAsync(host, "sleep-worker");
        var disable = await host.Operator.ApplyControlAsync(Disable(runId));
        await host.DrainAsync();

        var held = (await host.Agents.GetRunAsync(runId))!;

        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), held.Wait);
        Assert.Equal(["Sleep"], held.History.Select(h => h.Node));
        Assert.Equal(["Wake"], held.Pending.Select(h => h.Node));
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.DrainAsync();
        var delayed = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentWaitReason.Delay, delayed.Wait?.Reason);
        Assert.Equal(held.Pending, delayed.Pending);
    }

    [Theory]
    [InlineData("fan-out")]
    [InlineData("delay")]
    public async Task AStaleFanOutOrDelay_ThenARetryThatCompletes_LeavesTheOrphanPassThroughANoOp(string first)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SecondThoughtsAgent, RouteState>(new RouteState(first));

        var stale = await host.RunAttemptWithoutOutcomeAsync("stale-worker");
        Assert.True(AgentRuns.AppendsSuccessor(Decode(stale.Output)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("completed on retry", run.State.Deserialize(AgentTestJson.Default.RouteState)!.Path);
        Assert.Equal(["Decide"], run.History.Select(h => h.Node));
        var slots = await host.SlotsAsync(runId);
        Assert.Equal(2, slots.Count);
        Assert.All(slots, s => Assert.Equal(JobState.Succeeded, s.State));
        Assert.Null(await host.Harness.Store.GetJobOutputAsync(slots.Single(s => s.JobId != stale.Job.JobId).JobId));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "After");
    }

    [Fact]
    public async Task ADelay_CountsFromWhenTheNodeReturned_NotFromWhenItsAttemptStarted()
    {
        var host = new AgentTestHost();
        var clock = host.Services.GetRequiredService<ManualClock>();
        clock.Now = host.Harness.Now;
        await host.Agents.StartAsync<SlowSleeperAgent, RouteState>(new RouteState("x"));

        var attempt = await host.RunAttemptWithoutOutcomeAsync("slow-worker", clock);

        var delayed = Assert.IsType<SlotOutput.Delayed>(Decode(attempt.Output));
        Assert.Equal(host.Harness.Now + SlowSleeperAgent.Work + SlowSleeperAgent.Nap, delayed.Until);
    }

    [Fact]
    public async Task ADelayedNodeInRetryBackoff_ReadsAsRunning_NotWaitingOnTheDelay()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SlowSleeperAgent, RouteState>(new RouteState("x"));
        await host.Harness.RunDueAsync();
        Assert.Equal(AgentWaitReason.Delay, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);

        await host.Harness.AdvanceAsync(SlowSleeperAgent.Nap);

        var wake = (await host.SlotsAsync(runId)).Single(s => s.State == JobState.Scheduled);
        Assert.Equal(1, wake.Attempt);
        Assert.True(wake.DueTime > host.Harness.Now);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Running, run.Status);
        Assert.Null(run.Wait);
    }

    [Fact]
    public void ADelayPastTheLastInstant_IsDueAtTheLastInstant()
    {
        var agent = (RegisteredAgent<RouteState>)RouteAgent.Definition.Bind(AgentTestJson.Default);

        var step = agent.Lower(
            new NodeResult<RouteState>.Delay(TimeSpan.MaxValue, new NodeResult<RouteState>.Continue("B", new RouteState("x"))),
            DateTimeOffset.UtcNow,
            RouteCursor.Empty);

        Assert.Equal(DateTimeOffset.MaxValue, Assert.IsType<NodeStep.Delay>(step).Until);
    }

    [Fact]
    public async Task ACancelledBranch_ReadsAsSkipped_NotFailed()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");
        var fork = await RunWithOutcomeAsync(host, "fork-worker");

        var broken = LineageIds.Branch(fork.Job.JobId, "broken");
        Assert.Equal(CancelResult.CancelledImmediately, await host.Harness.Store.CancelJobAsync(broken, "operator", host.Harness.Now));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["broken: skipped", "docs: completed with docs result", "web: completed with web result"],
            run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Explode");
        Assert.Equal([("Plan", null), ("Search", "web"), ("Search", "docs"), ("Merge", null), ("Report", null)], run.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(5, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task AKillAfterTheForkAppend_RetriesIntoDuplicateMember_AndLeavesExactlyThreeBranchesAndOneJoin()
    {
        var host = new AgentTestHost(maxAttempts: 2);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");

        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        var forked = Assert.IsType<SlotOutput.Forked>(Decode(killed.Output));
        var retried = await host.Harness.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition
            {
                WorkflowId = runId,
                Members = AgentRuns.ForkMembers(
                    killed.Job.JobId, forked.Branches, AgentSlot.RawSeed(killed.Job.Payload), "default", JobTags.Empty, host.Harness.Now),
                IsAppend = true,
            },
            host.Harness.Now);
        Assert.Equal(WorkflowEnqueueResult.DuplicateMember, retried);

        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        var fork = (await host.Harness.Store.GetJobAsync(killed.Job.JobId))!;
        Assert.Equal((JobState.Succeeded, 2), (fork.State, fork.Attempt));
        var slots = (await host.SlotsAsync(runId)).Select(s => s.JobId).ToHashSet();
        Assert.Equal(7, slots.Count);
        Assert.Equal(3, new[] { "web", "docs", "broken" }.Count(name => slots.Contains(LineageIds.Branch(fork.JobId, name))));
        Assert.Contains(LineageIds.Derive(fork.JobId, LineageIds.Join), slots);
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AForkThatDeadLettersAfterItsAppend_LeavesAJoinThatEndsWithoutRetrying()
    {
        var host = new AgentTestHost(maxAttempts: 1);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");

        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");
        await host.DrainAsync();

        Assert.Equal(JobState.DeadLettered, (await host.Harness.Store.GetJobAsync(killed.Job.JobId))!.State);
        var join = (await host.Harness.Store.GetJobAsync(LineageIds.Derive(killed.Job.JobId, LineageIds.Join)))!;
        Assert.Equal((JobState.Succeeded, 1), (join.State, join.Attempt));
        Assert.Equal(AgentRunStatus.Failed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task EveryBranchCancelledBeforeTheForkCommits_TheJoinWaitsForTheForkRetry_AndTheRunCompletes()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(Survey);
        await RunWithOutcomeAsync(host, "plan-worker");
        var killed = await host.RunAttemptWithoutOutcomeAsync("killed-worker");

        foreach (var name in new[] { "web", "docs", "broken" })
        {
            var branch = LineageIds.Branch(killed.Job.JobId, name);
            Assert.Equal(JobState.AwaitingParent, (await host.Harness.Store.GetJobAsync(branch))!.State);
            await host.Operator.ApplyControlAsync(new AgentControlRequest
            {
                Verb = ControlVerb.Cancel, Scope = AgentControlScope.Execution(branch), Actor = "operator", Reason = "incident",
            });
        }
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(
            ["broken: skipped", "docs: skipped", "web: skipped"],
            run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found);
        var fork = (await host.Harness.Store.GetJobAsync(killed.Job.JobId))!;
        Assert.Equal((JobState.Succeeded, 2), (fork.State, fork.Attempt));
    }

    [Fact]
    public async Task ABranchNodeThatContinues_FailsItsBranch()
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<WanderingSurveyAgent, SurveyState>(Survey);

        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var reason = Assert.Single(run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found);
        Assert.Contains("Node 'Wander' ran as a fan-out branch", reason);
    }

    [Fact]
    public void AFanOut_NeedsOneToFifteenUniquelyNamedBranches_ToNodesTheAgentHas()
    {
        var start = new NodeResult<SurveyState>.Continue("Search", Survey);
        var join = new NodeResult<SurveyState>.Continue("Merge", Survey);
        static IEnumerable<(string, NodeResult<SurveyState>.Continue)> Named(NodeResult<SurveyState>.Continue start, params string[] names)
            => names.Select(n => (n, start));

        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.FanOut([], join));
        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.FanOut(Named(start, [.. Enumerable.Range(0, 16).Select(i => $"b{i}")]), join));
        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.FanOut(Named(start, "a", "a"), join));
        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.FanOut(Named(start, ""), join));
        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.FanOut(Named(start, new string('b', 65)), join));
        Assert.Equal(15, new NodeResult<SurveyState>.FanOut(Named(start, [.. Enumerable.Range(0, 15).Select(i => $"b{i}")]), join).Branches.Count);

        var agent = (RegisteredAgent<SurveyState>)SurveyAgent.Definition.Bind(AgentTestJson.Default);
        var nowhere = new NodeResult<SurveyState>.Continue("Nowhere", Survey);
        Assert.Throws<InvalidNodeResultException>(() => agent.Lower(new NodeResult<SurveyState>.FanOut(Named(nowhere, "a"), join), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
        Assert.Throws<InvalidNodeResultException>(() => agent.Lower(new NodeResult<SurveyState>.FanOut(Named(start, "a"), nowhere), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
        Assert.Throws<InvalidNodeResultException>(() => agent.Lower(new NodeResult<SurveyState>.Delay(TimeSpan.Zero, nowhere), DateTimeOffset.UnixEpoch, RouteCursor.Empty));
        Assert.ThrowsAny<ArgumentException>(() => new NodeResult<SurveyState>.Delay(TimeSpan.FromSeconds(-1), join));
    }

    [Fact]
    public async Task ADelayedSuccessor_WaitsUnclaimedUntilItsDueTime_AndNoPurgeDeletesTheRunMeanwhile()
    {
        var host = new AgentTestHost();
        var started = host.Harness.Now;
        var runId = await host.Agents.StartAsync<SleeperAgent, RouteState>(new RouteState("start"));

        await host.Harness.RunDueAsync();

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, waiting.Status);
        Assert.Equal(new AgentWait(AgentWaitReason.Delay, started + SleeperAgent.Nap), waiting.Wait);
        Assert.Equal(["Sleep"], waiting.History.Select(h => h.Node));
        Assert.Equal(["Wake"], waiting.Pending.Select(h => h.Node));
        var slots = await host.SlotsAsync(runId);
        Assert.Equal(3, slots.Count);
        var drained = slots.Where(s => s.State == JobState.Succeeded).Max(s => s.TerminalAt!.Value);

        Assert.Empty(await host.Harness.Store.ClaimAsync(new ClaimRequest(
            "eager-worker", ["default"], 10, AgentTestHost.LeaseDuration, started + SleeperAgent.Nap - TimeSpan.FromSeconds(1))));
        var tenYearsOn = drained.AddYears(10);
        Assert.Equal(0, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, tenYearsOn, 500));
        Assert.Equal(0, await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.DeadLetteredOrQuarantined, tenYearsOn, 500));
        Assert.Equal(3, (await host.SlotsAsync(runId)).Count);
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Wake");

        await host.Harness.AdvanceAsync(SleeperAgent.Nap + TimeSpan.FromMinutes(1));

        var woke = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, woke.Status);
        Assert.Null(woke.Wait);
        Assert.Equal("slept and woke", woke.State.Deserialize(AgentTestJson.Default.RouteState)!.Path);
        Assert.Single(host.Log.Runs, r => r.Node == "Wake");
    }

    private static AgentControlRequest Disable(Guid runId)
        => new() { Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident" };

    private static async Task<OrphanAttempt> RunWithOutcomeAsync(AgentTestHost host, string workerId)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync(workerId);
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, workerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
        return attempt;
    }

    private static SlotOutput Decode(ReadOnlyMemory<byte> output)
        => JsonSerializer.Deserialize(output.Span, AgentJson.Default.SlotOutput)!;
}
