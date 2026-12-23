using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentFanOutControlTests
{
    private static readonly string[] EveryBranch = ["broken", "docs", "web"];

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task AHoldAppliedAfterAFanOutCommits_StartsNoBranchNode_AndItsEndRunsEveryBranchAndTheJoin(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);

        var hold = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        Assert.Empty(host.Log.Runs);
        Assert.Equal(WaitOf(verb), (await host.Agents.GetRunAsync(runId))!.Wait);

        await EndAsync(host, verb, hold.ControlId);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var found = run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found;
        Assert.StartsWith("broken: failed (The branch ended DeadLettered", found[0]);
        Assert.Equal(["docs: completed with docs result", "web: completed with web result"], found[1..]);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Theory]
    [InlineData(ControlVerb.Disable)]
    [InlineData(ControlVerb.Quarantine)]
    public async Task ARunDrainWithAHoldAppliedAfterAFanOutCommits_StartsNoBranchNode_AndEndsTheRunDrainedOnceTheHoldEnds(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        var hold = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        Assert.Empty(host.Log.Runs);
        Assert.Equal(WaitOf(verb), (await host.Agents.GetRunAsync(runId))!.Wait);

        await EndAsync(host, verb, hold.ControlId);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Runs);
    }

    [Theory]
    [InlineData(ControlVerb.Cancel, null)]
    [InlineData(ControlVerb.Drain, null)]
    [InlineData(ControlVerb.Drain, ControlVerb.Disable)]
    [InlineData(ControlVerb.Drain, ControlVerb.Quarantine)]
    public async Task ARunCancelOrDrainAppliedBeforeAFanOutCommits_EndsTheRun_AndNoNodeRunsAfterIt(ControlVerb verb, ControlVerb? hold)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        if (hold is { } holding)
        {
            var held = await host.Operator.ApplyControlAsync(Control(holding, AgentControlScope.Run(runId)));
            await host.DrainAsync();
            Assert.Equal(WaitOf(holding), (await host.Agents.GetRunAsync(runId))!.Wait);
            await EndAsync(host, holding, held.ControlId);
        }
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(verb == ControlVerb.Cancel ? AgentRunStatus.Cancelled : AgentRunStatus.Drained, run.Status);
        Assert.Empty(run.Pending);
        Assert.Empty(host.Log.Runs);
    }

    [Fact]
    public async Task ADisableOfOneBranch_HoldsTheJoinUntilTheLiftRunsThatBranch()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;

        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
        await host.DrainAsync();

        Assert.Single(host.Log.Runs, r => r.Node == "Search");
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), held.Wait);
        Assert.Equal([("Plan", null), ("Search", "docs"), ("Explode", "broken")], held.History.Select(h => (h.Node, h.Branch)));
        Assert.Equal(3, held.Totals.NodeExecutions);

        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["docs: completed with docs result", "web: completed with web result"], run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found[1..]);
        Assert.Equal(6, run.History.Count);
        Assert.Equal(6, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARunDrainWithADisableOfOneBranch_EndsTheRunDrainedOnlyOnceTheLiftEndsThatBranch()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Run(runId)));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
        await host.DrainAsync();

        Assert.Empty(host.Log.Runs);
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Log.Runs);
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(ControlVerb.Disable, false)]
    [InlineData(ControlVerb.Disable, true)]
    [InlineData(ControlVerb.Quarantine, false)]
    [InlineData(ControlVerb.Quarantine, true)]
    public async Task AHoldOfEveryBranchOfTheWidestFanOut_StartsNoBranchNode_AndItsEndRunsEveryBranchAndTheJoin(ControlVerb verb, bool perBranch)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WideSurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        var branches = (await host.Agents.GetRunAsync(runId))!.Pending.Where(p => p.Branch is not null).ToList();
        Assert.Equal(NodeResult<SurveyState>.FanOut.MaxBranches, branches.Count);

        var holds = new List<AgentControl>();
        foreach (var scope in perBranch ? branches.Select(b => AgentControlScope.Execution(b.ExecutionId)) : [AgentControlScope.Run(runId)])
        {
            holds.Add(await host.Operator.ApplyControlAsync(Control(verb, scope)));
        }
        await host.DrainAsync();

        Assert.Empty(host.Log.Runs);
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, WaitOf(verb)), (held.Status, held.Wait));

        foreach (var hold in holds)
        {
            await EndAsync(host, verb, hold.ControlId);
        }
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(branches.Select(b => b.Branch).Order(StringComparer.Ordinal), run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found);
        Assert.Equal(branches.Count, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionCancelOfThePendingJoin_EndsTheRunCancelled_AndNoNodeRunsAfterIt(bool heldBranch)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        AgentControl? disable = null;
        if (heldBranch)
        {
            var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;
            disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
            await host.DrainAsync();
        }
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null);
        Assert.Equal("Merge", join.Node);
        var ranBefore = host.Log.Runs;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join.ExecutionId)));
        await host.DrainAsync();
        await AssertEndedCancelledAsync();
        if (disable is not null)
        {
            await EndAsync(host, ControlVerb.Disable, disable.ControlId);
            await host.DrainAsync();
            await AssertEndedCancelledAsync();
        }

        async Task AssertEndedCancelledAsync()
        {
            var run = (await host.Agents.GetRunAsync(runId))!;
            Assert.Equal(AgentRunStatus.Cancelled, run.Status);
            Assert.Empty(run.Pending);
            Assert.Equal(ranBefore, host.Log.Runs);
            Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
        }
    }

    [Fact]
    public async Task AnExecutionCancelOfThePendingJoin_LiftedBetweenTheSweepsCancels_CancelsOnlyTheHeldBranch_AndTheJoinRuns()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var pending = (await host.Agents.GetRunAsync(runId))!.Pending;
        var (web, join) = (pending.Single(p => p.Branch == "web").ExecutionId, pending.Single(p => p.Branch is null).ExecutionId);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
        await host.DrainAsync();
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join)));
        var cancels = 0;
        var liftedBeforeTheSecondCancel = StoreSpy.Wrap(host.Harness.Store, method =>
        {
            if (method == nameof(IAgentControlStore.CancelJobWhileActiveAsync) && ++cancels == 2)
            {
                Assert.Equal(ControlLiftResult.Lifted, host.Operator.LiftControlAsync(cancel.ControlId, "bob").AsTask().GetAwaiter().GetResult());
            }
        });

        await host.RunAttemptWithoutOutcomeAsync("sweeper", store: liftedBeforeTheSecondCancel);
        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        Assert.Equal(2, cancels);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["docs: completed with docs result", "web: skipped"], run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found[1..]);
        Assert.Single(host.Log.Runs, r => r.Node == "Search");
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionCancelOfThePendingJoin_IsWhatExplainReports_WhileABranchIsLive(bool heldBranch)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        if (heldBranch)
        {
            var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;
            await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(web)));
            await host.DrainAsync();
        }
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join)));

        var explained = (await host.Operator.ExplainAsync(runId))!;
        Assert.Equal(AgentControlMode.Cancel, explained.Mode);
        Assert.Contains(explained.Reasons, r => r.StartsWith($"Cancel execution {join:D}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExecutionCancelOfAJoinListedBeforeItsForkCommits_EndsTheRunCancelled_AndNoBranchRuns()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        Assert.Single(await host.Harness.Store.ClaimAsync(new ClaimRequest("dies", ["default"], 1, AgentTestHost.LeaseDuration, host.Harness.Now)));
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null);
        Assert.Null(await host.Harness.Store.GetJobAsync(join.ExecutionId));

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join.ExecutionId)) with { RunId = runId });
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Empty(run.Pending);
        Assert.Empty(host.Log.Runs);
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(ControlVerb.Disable, false)]
    [InlineData(ControlVerb.Disable, true)]
    [InlineData(ControlVerb.Quarantine, false)]
    [InlineData(ControlVerb.Quarantine, true)]
    public async Task AnExecutionCancelOfAJoinListedBeforeOrWhileAHoldReachesItsFork_EndsTheRunCancelled_AndNoNodeRunsAfterTheHoldEnds(ControlVerb verb, bool whileHeld)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (runId, listed) = await ReadPendingAroundARunHoldAsync(host, verb, whileHeld);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(listed.Single(p => p.Branch is null).ExecutionId)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Empty(run.Pending);
        Assert.Empty(host.Log.Runs);
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(ControlVerb.Disable, false)]
    [InlineData(ControlVerb.Disable, true)]
    [InlineData(ControlVerb.Quarantine, false)]
    [InlineData(ControlVerb.Quarantine, true)]
    public async Task AnExecutionCancelOfABranchListedBeforeOrWhileAHoldReachesItsFork_SkipsThatBranch_AndTheJoinRunsAfterTheHoldEnds(ControlVerb verb, bool whileHeld)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (runId, listed) = await ReadPendingAroundARunHoldAsync(host, verb, whileHeld);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(listed.Single(p => p.Branch == "web").ExecutionId)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["docs: completed with docs result", "web: skipped"], run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found[1..]);
        Assert.Single(host.Log.Runs, r => r.Node == "Search");
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task AnExecutionCancelOfOneBranch_SkipsOnlyThatBranch_AndTheJoinRuns()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(web)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["docs: completed with docs result", "web: skipped"], run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found[1..]);
        Assert.Single(host.Log.Runs, r => r.Node == "Search");
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
        Assert.Equal(5, run.History.Count);
        Assert.Equal(5, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task AnExecutionDisableOfThePendingJoin_RunsEveryBranch_AndHoldsOnlyTheJoinUntilTheLift()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;

        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(join)));
        await host.DrainAsync();

        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);

        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionDrainOfOneBranch_RunsEveryBranch_AndEndsTheRunDrainedAtTheJoin(bool listedBeforeTheForkCommits)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        Guid runId;
        if (listedBeforeTheForkCommits)
        {
            runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
            var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
            await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        }
        else
        {
            runId = await ForkAsync(host);
        }
        var web = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;
        Assert.Equal(listedBeforeTheForkCommits, await host.Harness.Store.GetJobAsync(web) is null);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(web)) with { RunId = runId });
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Drained, run.Status);
        Assert.Empty(run.Pending);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionDrainOfABranchThatADisableHolds_EndsTheRunDrainedAtTheJoinOnceTheLiftEndsThatBranch(bool listedWhileHeld)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var listed = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == "web").ExecutionId;
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Execution(listed)));
        await host.DrainAsync();
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), held.Wait);
        var resumer = held.Pending.Single(p => p.Branch == "web").ExecutionId;
        Assert.NotEqual(listed, resumer);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(listedWhileHeld ? resumer : listed)));
        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Drained, run.Status);
        Assert.Empty(run.Pending);
        Assert.Equal(listedWhileHeld ? 2 : 1, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
        Assert.All(await host.SlotsAsync(runId), slot => Assert.True(slot.State.IsTerminal(), $"{slot.JobId} is {slot.State}"));
    }

    [Theory]
    [InlineData(ControlVerb.Drain, "web", AgentRunStatus.Drained)]
    [InlineData(ControlVerb.Cancel, null, AgentRunStatus.Cancelled)]
    [InlineData(ControlVerb.Disable, "web", AgentRunStatus.Waiting)]
    public async Task AnExecutionControlOfAnIdListedBeforeTheForkCommits_OutlivesTheCleanup_AndReachesTheForkedSlot(
        ControlVerb verb, string? branch, AgentRunStatus status)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        var listed = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch == branch).ExecutionId;
        Assert.Null(await host.Harness.Store.GetJobAsync(listed));
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(listed)) with { RunId = runId });

        await host.Harness.Store.DeleteOrphanedControlsAsync();
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(status, run.Status);
        Assert.Contains(control.ControlId, (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
        if (verb == ControlVerb.Disable)
        {
            Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), run.Wait);
        }
        else
        {
            Assert.Empty(run.Pending);
            Assert.DoesNotContain(host.Log.Runs, r => r.Node == "Merge");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExecutionControlOfAnIdListedBeforeTheForkCommits_ThatNamesNoRunThatExists_IsRefused_AndStoresNothing(bool namesARun)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (_, join) = await ListBeforeTheForkCommitsAsync(host);
        var request = Control(ControlVerb.Cancel, AgentControlScope.Execution(join)) with { RunId = namesARun ? Guid.NewGuid() : null };

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Operator.ApplyControlAsync(request));

        Assert.Empty(await host.Operator.ListControlsAsync());
        Assert.Equal(0, await host.Harness.Store.ReadControlEpochAsync());
    }

    [Theory]
    [InlineData(ControlVerb.Drain, "web")]
    [InlineData(ControlVerb.Cancel, null)]
    [InlineData(ControlVerb.Disable, "web")]
    [InlineData(ControlVerb.Quarantine, null)]
    public async Task AnExecutionControlOfAnIdListedBeforeTheForkCommits_ThatNamesAnotherRun_ActsOnNeitherRun(ControlVerb verb, string? branch)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var listing = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        var listed = (await host.Agents.GetRunAsync(listing))!.Pending.Single(p => p.Branch == branch).ExecutionId;
        var other = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));

        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Execution(listed)) with { RunId = other });
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(listing))!.Status);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(other))!.Status);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Merge"));
    }

    [Fact]
    public async Task AnExecutionControl_ThatNamesARunOtherThanItsJobs_IsRefused_AndStoresNothing()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var other = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var execution = (await host.Agents.GetRunAsync(runId))!.Pending[0].ExecutionId;
        Assert.NotNull(await host.Harness.Store.GetJobAsync(execution));

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Operator.ApplyControlAsync(
            Control(ControlVerb.Cancel, AgentControlScope.Execution(execution)) with { RunId = other }));

        Assert.Empty(await host.Operator.ListControlsAsync());
        var applied = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(execution)) with { RunId = runId });
        Assert.Contains(applied.ControlId, (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Fact]
    public async Task ARepeatApply_ThatNamesAnotherRun_Conflicts()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (runId, join) = await ListBeforeTheForkCommitsAsync(host);
        var request = Control(ControlVerb.Cancel, AgentControlScope.Execution(join)) with { RunId = runId };
        var applied = await host.Operator.ApplyControlAsync(request);

        Assert.Equal(applied, await host.Operator.ApplyControlAsync(request));
        Assert.Equal(applied, await host.Operator.ApplyControlAsync(request with { RunId = null }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Operator.ApplyControlAsync(request with { RunId = Guid.NewGuid() }));
    }

    public static TheoryData<string> ScopesThatNameNoRun => ["run", "tenant", "global"];

    [Theory]
    [MemberData(nameof(ScopesThatNameNoRun))]
    public async Task AControlThatNamesARun_AtAScopeOtherThanAnExecution_IsRefusedBeforeTheGateIsAsked(string level)
    {
        var host = new AgentTestHost();
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var scope = level switch
        {
            "run" => AgentControlScope.Run(runId),
            "tenant" => AgentControlScope.Attribute("tenant", "acme"),
            _ => AgentControlScope.Global,
        };

        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, scope) with { RunId = runId }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, scope)));
    }

    [Fact]
    public async Task TheCleanup_KeepsAControlOfAnIdListedBeforeTheForkCommits_UntilItsEndedRunIsPurged()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var (runId, join) = await ListBeforeTheForkCommitsAsync(host);
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join)) with { RunId = runId });
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);

        Assert.Equal(0, await host.Harness.Store.DeleteOrphanedControlsAsync());
        Assert.Equal([cancel.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));

        while (await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 100) > 0)
        {
        }
        Assert.Null(await host.Agents.GetRunAsync(runId));

        Assert.Equal(1, await host.Harness.Store.DeleteOrphanedControlsAsync());
        Assert.Empty(await host.Operator.ListControlsAsync());
    }

    [Fact]
    public async Task AnExecutionDrainOfThePendingJoin_RunsEveryBranchAndTheJoin_AndEndsTheRunDrainedAfterIt()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await ForkAsync(host);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(join)));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Drained, run.Status);
        Assert.Equal(["docs: completed with docs result", "web: completed with web result"], run.State.Deserialize(AgentTestJson.Default.SurveyState)!.Found[1..]);
        Assert.Equal(2, host.Log.Runs.Count(r => r.Node == "Search"));
        Assert.Single(host.Log.Runs, r => r.Node == "Merge");
    }

    [Fact]
    public async Task ARerunOfARunningJoin_UnderAnExecutionDrainOfOneOfItsBranches_IsRefusedAsDraining_AndCancelsNothing()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WideSurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        var pending = (await host.Agents.GetRunAsync(runId))!.Pending;
        var (branch, join) = (pending.First(p => p.Branch is not null).ExecutionId, pending.Single(p => p.Branch is null).ExecutionId);
        OrphanAttempt attempt;
        while ((attempt = await host.RunAttemptWithoutOutcomeAsync("w1")).Job.JobId != join)
        {
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(branch)));

        var rerun = await host.Operator.RerunAsync(join, "alice", "stuck");

        Assert.Equal(AgentRerunOutcome.Draining, rerun.Outcome);
        Assert.False((await host.Harness.Store.GetJobAsync(join))!.CancelRequested);
    }

    [Fact]
    public async Task ARerunOfAJoinThatADisableHolds_CountsTheCancelledJoinAndItsRerun_LikeItsHistory()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WideSurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;
        OrphanAttempt attempt;
        while ((attempt = await host.RunAttemptWithoutOutcomeAsync("w1")).Job.JobId != join)
        {
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(join, "alice", "stuck")).Outcome);
        await host.Harness.Store.ReportOutcomeAsync(join, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Cancelled("rerun"), host.Harness.Now);
        await host.DrainAsync();

        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(2, run.History.Count(h => h.Node == "Merge"));
        Assert.Equal(run.History.Count, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARerunOfTheRerunOfAJoinThatADisableHeld_CountsEveryExecution_LikeItsHistory()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WideSurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;
        OrphanAttempt attempt;
        while ((attempt = await host.RunAttemptWithoutOutcomeAsync("w1")).Job.JobId != join)
        {
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(join, "alice", "stuck")).Outcome);
        await host.Harness.Store.ReportOutcomeAsync(join, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Cancelled("rerun"), host.Harness.Now);
        await host.DrainAsync();
        await EndAsync(host, ControlVerb.Disable, disable.ControlId);
        OrphanAttempt resumed;
        while ((resumed = await host.RunAttemptWithoutOutcomeAsync("w1")).Job.WireName != AgentSlot.WireName)
        {
            await host.Harness.Store.ReportOutcomeAsync(
                resumed.Job.JobId, resumed.WorkerId, resumed.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: resumed.Output);
        }

        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(resumed.Job.JobId, "alice", "stuck again")).Outcome);
        await host.Harness.Store.ReportOutcomeAsync(resumed.Job.JobId, resumed.WorkerId, resumed.Job.Attempt, new JobOutcome.Cancelled("rerun"), host.Harness.Now);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(3, run.History.Count(h => h.Node == "Merge"));
        Assert.Equal(run.History.Count, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARerunOfARunningBranch_UnderAnExecutionCancelOfItsJoin_IsRefusedAsCancelled()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<WideSurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;
        var branch = (await host.RunAttemptWithoutOutcomeAsync("w1")).Job.JobId;
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(join)));

        var rerun = await host.Operator.RerunAsync(branch, "alice", "stuck");

        Assert.Equal(AgentRerunOutcome.Cancelled, rerun.Outcome);
    }

    /// <summary>Starts a survey run and runs its start node and the slot that appends its branches.</summary>
    private static async Task<Guid> ForkAsync(AgentTestHost host)
    {
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await RunToTheFanOutAsync(host);
        Assert.Equal(EveryBranch, (await host.Agents.GetRunAsync(runId))!.Pending.Select(p => p.Branch).OfType<string>().Order(StringComparer.Ordinal));
        return runId;
    }

    private static async Task<(Guid RunId, Guid Join)> ListBeforeTheForkCommitsAsync(AgentTestHost host)
    {
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        var join = (await host.Agents.GetRunAsync(runId))!.Pending.Single(p => p.Branch is null).ExecutionId;
        Assert.Null(await host.Harness.Store.GetJobAsync(join));
        return (runId, join);
    }

    /// <summary>Runs the start node of the run just started and the slot that appends its branches.</summary>
    private static async Task RunToTheFanOutAsync(AgentTestHost host)
    {
        foreach (var _ in new[] { "Plan", "fork" })
        {
            var attempt = await host.RunAttemptWithoutOutcomeAsync("w1");
            await host.Harness.Store.ReportOutcomeAsync(
                attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output);
        }
    }

    /// <summary>
    /// Starts a survey run and runs its start node. Then it applies <paramref name="verb"/> to the run, runs the run until
    /// the hold stops it, and ends the hold. It returns what the run listed as pending before the slot that appends the
    /// branches ran, or, when <paramref name="whileHeld"/>, while the hold held the run.
    /// </summary>
    private static async Task<(Guid RunId, IReadOnlyList<AgentNodeExecution> Listed)> ReadPendingAroundARunHoldAsync(
        AgentTestHost host, ControlVerb verb, bool whileHeld)
    {
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        var plan = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(plan.Job.JobId, plan.WorkerId, plan.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: plan.Output);
        var hold = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        var listed = (await host.Agents.GetRunAsync(runId))!.Pending;

        await host.DrainAsync();
        Assert.Empty(host.Log.Runs);
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(WaitOf(verb), held.Wait);
        listed = whileHeld ? held.Pending : listed;
        Assert.Equal(EveryBranch, listed.Select(p => p.Branch).OfType<string>().Order(StringComparer.Ordinal));
        Assert.Single(listed, p => p.Branch is null);
        await EndAsync(host, verb, hold.ControlId);
        return (runId, listed);
    }

    private static AgentWait WaitOf(ControlVerb verb)
        => new(verb == ControlVerb.Quarantine ? AgentWaitReason.Quarantined : AgentWaitReason.Paused, null);

    private static async Task EndAsync(AgentTestHost host, ControlVerb verb, Guid controlId)
        => Assert.Equal(
            ControlLiftResult.Lifted,
            verb == ControlVerb.Quarantine
                ? await host.Operator.ReleaseQuarantineAsync(controlId, "bob")
                : await host.Operator.LiftControlAsync(controlId, "bob"));
}
