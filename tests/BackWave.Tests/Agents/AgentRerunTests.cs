using System.Text.Json;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentRerunTests
{
    private const string Actor = "alice";

    private static AgentTestHost Host(int maxAttempts = 3, int? maxReruns = null)
        => new(maxAttempts: maxAttempts, gates: AgentTestHost.AllowEverything, maxReruns: maxReruns);

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = Actor, Reason = "incident" };

    /// <summary>Starts a run and runs its first slot until it returns or blocks in the gate. Returns the run and the root slot.</summary>
    private static async Task<(Guid RunId, Guid Root)> StartAsync(AgentTestHost host, RerunState? state = null)
    {
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(state ?? new RerunState(0));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        await host.Harness.RunDueAsync();
        return (runId, root);
    }

    /// <summary>Lets a node that ignores its token return, and waits until its handler has appended what it appends.</summary>
    private static async Task ReleaseAsync(AgentTestHost host, Guid runId, int members)
    {
        host.Gate.Release.SetResult();
        for (var tries = 0; (await host.SlotsAsync(runId)).Count < members; tries++)
        {
            Assert.True(tries < 500, "The released node never appended its successor.");
            await Task.Delay(10);
        }
    }

    private static async Task<JobRecord> JobAsync(AgentTestHost host, Guid jobId) => (await host.Harness.Store.GetJobAsync(jobId))!;

    private static async Task<IReadOnlyList<GovernanceRecord>> RecordsAsync(AgentTestHost host, Guid runId, GovernanceRecordKind kind)
        => [.. (await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = kind, Limit = 200 })).Select(r => r.Record)];

    private static async Task<GovernanceRecord> ResolvedAsync(AgentTestHost host, Guid runId, Guid of, RerunResolution resolution, string reasonCode)
    {
        var requested = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested), r => r.RelatedId == of);
        var resolved = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.RerunResolved));
        Assert.Equal(of, requested.RelatedId);
        Assert.Equal(GovernanceActorKind.Operator, requested.ActorKind);
        Assert.Equal(Actor, requested.Actor);
        Assert.Equal(of, resolved.RelatedId);
        Assert.Equal(requested.ExecutionId, resolved.ExecutionId);
        Assert.Equal(resolution.ToString(), resolved.Outcome);
        Assert.Equal(reasonCode, resolved.ReasonCode);
        return resolved;
    }

    private static int RunsOf(AgentTestHost host, string node) => host.Log.Runs.Count(r => r.Node == node);

    [Fact]
    public async Task ANodeThatHonorsTheCancel_IsRerunOnceWithFreshAttempts_AndOneContinuationStaysLive()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        var rerun = result.RerunId!.Value;
        Assert.Equal(JobState.Cancelled, (await JobAsync(host, root)).State);
        Assert.Equal(1, (await JobAsync(host, rerun)).Attempt);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal([("Work", 1), ("Work", 1), ("Finish", 1)], host.Log.Runs);
        Assert.Equal(new AgentNodeExecution(rerun, "Work", RerunOf: root), run.History.Single(h => h.ExecutionId == rerun));
        Assert.Single(run.History, h => h.Node == "Finish");
        Assert.Empty(run.Pending);
        Assert.Equal(1, run.State.GetProperty("Worked").GetInt32());
        var resolved = await ResolvedAsync(host, runId, root, RerunResolution.TokenHonored, "ran");
        Assert.Equal(rerun, resolved.ExecutionId);
    }

    [Fact]
    public async Task ANodeThatIgnoresTheCancelAndSucceeds_LeavesTheRerunANoOp_AndOneContinuationStaysLive()
    {
        var host = Host();
        host.Gate.IgnoreTheToken();
        var (runId, root) = await StartAsync(host);

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await ReleaseAsync(host, runId, members: 3);
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Equal(JobState.Succeeded, (await JobAsync(host, root)).State);
        Assert.Equal(JobState.Succeeded, (await JobAsync(host, result.RerunId!.Value)).State);
        Assert.Null(await host.Harness.Store.GetJobOutputAsync(result.RerunId.Value));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(1, RunsOf(host, "Work"));
        Assert.Equal(1, RunsOf(host, "Finish"));
        Assert.DoesNotContain(run.History, h => h.ExecutionId == result.RerunId);
        await ResolvedAsync(host, runId, root, RerunResolution.ReturnedAfterRequest, "no-op");
    }

    [Fact]
    public async Task ARerun_CountsAsANewNodeExecution_TowardMaxNodeExecutions()
    {
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            agentOptions: (type, options) =>
            {
                if (type == typeof(RerunAgent))
                {
                    options.Limits(l => l.MaxNodeExecutions = 2);
                }
            });
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.StartsWith("LimitExceeded", run.FailureReason);
        Assert.Equal(["Work", "Work"], host.Log.Runs.Select(r => r.Node));
        Assert.Equal(2, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARerunStoppedByMaxNodeExecutions_RecordsItsResolution_AndThatTheNodeDidNotRun()
    {
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            agentOptions: (type, options) =>
            {
                if (type == typeof(RerunAgent))
                {
                    options.Limits(l => l.MaxNodeExecutions = 1);
                }
            });
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        Assert.StartsWith("LimitExceeded", (await host.Agents.GetRunAsync(runId))!.FailureReason);
        Assert.Equal(1, RunsOf(host, "Work"));
        var resolved = await ResolvedAsync(host, runId, root, RerunResolution.TokenHonored, "no-op");
        Assert.Equal(result.RerunId, resolved.ExecutionId);
    }

    [Fact]
    public async Task TheCap_CountsTheRerunsOfALineage_AcrossAHold()
    {
        var host = Host(maxReruns: 1);
        host.Gate.HonorTheToken().HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        var first = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();
        await host.Operator.LiftControlAsync(disable.ControlId, Actor);
        await host.DrainAsync();
        var resumed = LineageIds.Derive(first.RerunId!.Value, LineageIds.Next);
        Assert.Equal(JobState.Leased, (await JobAsync(host, resumed)).State);

        var refused = await host.Operator.RerunAsync(resumed, Actor, "stuck again");

        Assert.Equal(AgentRerunOutcome.LimitReached, refused.Outcome);
        Assert.False((await JobAsync(host, resumed)).CancelRequested);
    }

    [Fact]
    public async Task ARepeatedRequest_ReturnsTheSameResult_AndAppendsNothing()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var first = await host.Operator.RerunAsync(root, Actor, "stuck");
        var members = (await host.SlotsAsync(runId)).Count;
        var again = await host.Operator.RerunAsync(root, Actor, "stuck");

        Assert.Equal(first, again);
        Assert.Equal(members, (await host.SlotsAsync(runId)).Count);
        Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested), r => r.RelatedId == root);

        await host.DrainAsync();
        var afterTheRun = await host.Operator.RerunAsync(root, Actor, "stuck");
        Assert.Equal(first, afterTheRun);
        Assert.Equal(members + 1, (await host.SlotsAsync(runId)).Count);
        Assert.Equal(2, RunsOf(host, "Work"));
    }

    [Fact]
    public async Task TheRequest_IsRecordedBeforeTheRerunSlotIsAppended_AndStaysWhenTheCancelFails()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var recordedAtAppend = -1;
        var store = StoreSpy.Wrap(host.Harness.Store, method =>
        {
            switch (method)
            {
                case nameof(IJobStore.EnqueueWorkflowAsync):
                    recordedAtAppend = RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested).GetAwaiter().GetResult().Count;
                    break;
                case nameof(IJobStore.CancelJobAsync):
                    throw new SimulatedCrash();
            }
        });
        var stopping = new BackWaveOperator(store, host.Harness.Client.Clock).Agents(host.Services);

        await Assert.ThrowsAsync<SimulatedCrash>(() => stopping.RerunAsync(root, Actor, "stuck").AsTask());

        Assert.Equal(1, recordedAtAppend);
        var pending = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested));
        Assert.Equal((root, "Pending", Actor), (pending.RelatedId!.Value, pending.Outcome!, pending.Actor!));
        Assert.False((await JobAsync(host, root)).CancelRequested);

        var retried = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, retried.Outcome);
        Assert.Equal(
            [(root, "Pending"), (pending.RecordId, nameof(CancelResult.CancellationRequested))],
            (await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested)).Select(r => (r.RelatedId!.Value, r.Outcome!)));
        await ResolvedAsync(host, runId, root, RerunResolution.TokenHonored, "ran");
    }

    [Fact]
    public async Task ARepeatByAnotherOperator_LeavesItsOwnRecord()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var first = await host.Operator.RerunAsync(root, Actor, "stuck");
        var again = await host.Operator.RerunAsync(root, "bob", "still stuck");

        Assert.Equal(first, again);
        var requests = (await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested)).Where(r => r.RelatedId == root);
        Assert.Equal([Actor, "bob"], requests.Select(r => r.Actor));
    }

    [Fact]
    public async Task TheCap_RefusesARerunOfALineageThatReachedIt()
    {
        var host = Host(maxReruns: 1);
        host.Gate.HonorTheToken().HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var first = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();
        var rerun = first.RerunId!.Value;
        Assert.Equal(JobState.Leased, (await JobAsync(host, rerun)).State);
        var members = (await host.SlotsAsync(runId)).Count;

        var refused = await host.Operator.RerunAsync(rerun, Actor, "stuck again");

        Assert.Equal(AgentRerunOutcome.LimitReached, refused.Outcome);
        Assert.Null(refused.RerunId);
        Assert.Equal(members, (await host.SlotsAsync(runId)).Count);
        Assert.False((await JobAsync(host, rerun)).CancelRequested);
    }

    [Fact]
    public async Task UnderTheDefaultCap_ARerunOfARerun_IsAllowed()
    {
        var host = Host();
        host.Gate.HonorTheToken().HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var first = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        var second = await host.Operator.RerunAsync(first.RerunId!.Value, Actor, "stuck again");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, second.Outcome);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(3, RunsOf(host, "Work"));
        Assert.Equal(1, RunsOf(host, "Finish"));
        Assert.Equal(first.RerunId, run.History.Single(h => h.ExecutionId == second.RerunId).RerunOf);
    }

    [Fact]
    public async Task AnEffectProposedByANodeWhoseRerunWasRequested_IsDenied()
    {
        var host = Host();
        host.Gate.IgnoreTheToken();
        var (runId, root) = await StartAsync(host, new RerunState(0, Propose: true));

        await host.Operator.RerunAsync(root, Actor, "wrong");
        await ReleaseAsync(host, runId, members: 3);
        await host.DrainAsync();

        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal(GovernanceDecision.Deny, decision.Decision);
        Assert.Equal("rerun-requested", decision.ReasonCode);
        Assert.Equal(root, decision.ActionId);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied", run.State.GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task AnEffectWithNoRerunRequested_IsDispatched()
    {
        var host = Host();
        var (runId, _) = await StartAsync(host, new RerunState(0, Propose: true));
        await host.DrainAsync();

        Assert.Single(host.Ledger.Calls);
        Assert.Equal("succeeded refund-1", (await host.Agents.GetRunAsync(runId))!.State.GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task AGovernedStepRerunWhileItsDispatchDies_RecordsOutcomeUnknown_AndTheRulesDecideAgainOnTheSameKey()
    {
        var host = Host();
        Guid governed = default;
        var reruns = 0;
        host.Ledger.AfterRefund = () =>
        {
            if (reruns++ == 0)
            {
                var result = host.Operator.RerunAsync(governed, Actor, "dispatch hangs").AsTask().GetAwaiter().GetResult();
                Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
                throw new SimulatedCrash();
            }
        };
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0, Propose: true));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        governed = LineageIds.Derive(root, LineageIds.Next);

        await host.DrainAsync();

        Assert.Equal(JobState.Cancelled, (await JobAsync(host, governed)).State);
        var rerun = LineageIds.Derive(governed, "rerun");
        Assert.Equal([(root.ToString("D"), governed), (root.ToString("D"), rerun)], host.Ledger.Calls.Select(c => (c.Key, c.Execution)));
        Assert.Single(host.Ledger.Refunds);
        Assert.Empty(host.Ledger.Undecided);
        var decisions = await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision);
        Assert.Equal([governed, rerun], decisions.Select(d => d.ExecutionId!.Value));
        Assert.All(decisions, d => Assert.Equal(GovernanceDecision.Allow, d.Decision));
        var unknown = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.OutcomeUnknown));
        Assert.Equal(decisions[0].RecordId, unknown.RelatedId);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("succeeded refund-1", run.State.GetProperty("Outcome").GetString());
        await ResolvedAsync(host, runId, governed, RerunResolution.CancelOrShutdownWon, "ran");
    }

    [Fact]
    public async Task ANodeThatDeadLettered_IsRerunWithAFreshAttemptBudget()
    {
        var host = Host(maxAttempts: 2);
        host.Gate.Fail().Fail();
        var (runId, root) = await StartAsync(host);
        await host.DrainAsync();
        Assert.Equal(JobState.DeadLettered, (await JobAsync(host, root)).State);
        Assert.Equal(AgentRunStatus.Failed, (await host.Agents.GetRunAsync(runId))!.Status);

        var result = await host.Operator.RerunAsync(root, Actor, "fixed the tool");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal([("Work", 1), ("Work", 2), ("Work", 1), ("Finish", 1)], host.Log.Runs);
        await ResolvedAsync(host, runId, root, RerunResolution.EndedBeforeRequest, "ran");
    }

    [Fact]
    public async Task ARerunOfADeadLetteredGovernedSlot_AfterAPurgePastTheCutoff_ThenARevoke_TellsTheNodeUnknown()
    {
        var retention = TimeSpan.FromMinutes(1);
        var host = Host(maxAttempts: 1);
        host.Ledger.CrashesLeft = 1;
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m));
        await host.DrainAsync();
        var governed = Assert.Single(await host.SlotsAsync(runId), s => s.State == JobState.DeadLettered).JobId;
        Assert.Equal(AgentRunStatus.Failed, (await host.Agents.GetRunAsync(runId))!.Status);

        await AgentGovernance.PurgeAsync(host.Harness.Store, host.Harness.Now + retention + TimeSpan.FromSeconds(1), retention, CancellationToken.None);
        Assert.Equal(AgentRerunOutcome.Requested, (await host.Operator.RerunAsync(governed, Actor, "the refund service is back")).Outcome);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Capability("payments.refund")));
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.StartsWith("unknown: ", run.State.Deserialize(AgentTestJson.Default.RefundState)!.Outcome);
        Assert.Equal(
            [GovernanceDecision.Allow, GovernanceDecision.Deny],
            (await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision)).Select(d => d.Decision!.Value));
        Assert.Single(host.Ledger.Calls);
    }

    [Fact]
    public async Task ARerunThatDeadLettersAgain_CountsBothExecutions_LikeItsHistory()
    {
        var host = Host(maxAttempts: 1);
        host.Gate.Fail().Fail();
        var (runId, root) = await StartAsync(host);
        await host.DrainAsync();

        var result = await host.Operator.RerunAsync(root, Actor, "try once more");
        await host.DrainAsync();

        Assert.Equal(JobState.DeadLettered, (await JobAsync(host, result.RerunId!.Value)).State);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal([root, result.RerunId.Value], run.History.Select(h => h.ExecutionId));
        Assert.Equal(2, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ANodeCancelledWhileItWaitsToRetry_CountsTheAttemptItRan_LikeItsHistory()
    {
        var host = Host();
        host.Gate.Fail();
        var (runId, root) = await StartAsync(host);

        Assert.Equal(CancelResult.CancelledImmediately, await host.Harness.Store.CancelJobAsync(root, "operator", host.Harness.Now));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal(["Work"], run.History.Select(h => h.Node));
        Assert.Equal(1, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ANodeWaitingToRetry_IsCancelledAtOnce_AndRerunNow()
    {
        var host = Host();
        host.Gate.Fail();
        var (runId, root) = await StartAsync(host);
        var waiting = await JobAsync(host, root);
        Assert.Equal((JobState.Scheduled, 1), (waiting.State, waiting.Attempt));

        var result = await host.Operator.RerunAsync(root, Actor, "do not wait");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal([("Work", 1), ("Work", 1), ("Finish", 1)], host.Log.Runs);
        await ResolvedAsync(host, runId, root, RerunResolution.CancelOrShutdownWon, "ran");
    }

    [Fact]
    public async Task ANodeThatSucceededBeforeTheRequest_EndedFirst_RecordsBoth_AndAppendsNothing()
    {
        var host = Host();
        var (runId, root) = await StartAsync(host);
        await host.DrainAsync();
        var members = (await host.SlotsAsync(runId)).Count;

        var result = await host.Operator.RerunAsync(root, Actor, "late");

        Assert.Equal(new AgentRerunResult(root, AgentRerunOutcome.EndedFirst), result with { Reason = null });
        Assert.Equal(members, (await host.SlotsAsync(runId)).Count);
        await ResolvedAsync(host, runId, root, RerunResolution.EndedBeforeRequest, "no-op");
        Assert.Equal(result, await host.Operator.RerunAsync(root, Actor, "late"));
    }

    [Theory]
    [InlineData(ControlVerb.Cancel, AgentRerunOutcome.Cancelled)]
    [InlineData(ControlVerb.Quarantine, AgentRerunOutcome.Quarantined)]
    public async Task ACancelOrAQuarantineOfTheRun_RefusesTheRerun_AndChangesNothing(ControlVerb verb, AgentRerunOutcome refused)
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);
        await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        var members = (await host.SlotsAsync(runId)).Count;

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");

        Assert.Equal(refused, result.Outcome);
        Assert.Equal(members, (await host.SlotsAsync(runId)).Count);
        Assert.False((await JobAsync(host, root)).CancelRequested);
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested));
    }

    [Fact]
    public async Task UnderADisable_TheRerunIsAllowed_AndHolds_UntilTheLift()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        var held = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Waiting, held.Status);
        Assert.Equal(AgentWaitReason.Paused, held.Wait!.Reason);
        Assert.Equal(1, RunsOf(host, "Work"));
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.RerunResolved));

        await host.Operator.LiftControlAsync(disable.ControlId, Actor);
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(2, RunsOf(host, "Work"));
        await ResolvedAsync(host, runId, root, RerunResolution.TokenHonored, "ran");
    }

    [Fact]
    public async Task ADrainOfTheNodeAppliedAfterTheRequest_EndsTheRunDrained_AndTheResolutionSaysTheNodeDidNotRun()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, AgentControlScope.Execution(root)));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(1, RunsOf(host, "Work"));
        await ResolvedAsync(host, runId, root, RerunResolution.TokenHonored, "no-op");
    }

    [Fact]
    public async Task AnActorNamedLikeTheCancelCause_LeavesACancelBetweenAttemptsACancelThatWon()
    {
        var host = Host();
        host.Gate.Fail();
        var (runId, root) = await StartAsync(host);

        await host.Operator.RerunAsync(root, "operator-cancel", "do not wait");
        await host.DrainAsync();

        var resolved = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.RerunResolved));
        Assert.Equal((nameof(RerunResolution.CancelOrShutdownWon), "ran"), (resolved.Outcome!, resolved.ReasonCode!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnderADrainThatCoversTheNode_TheRerunIsRefused_AndCancelsNothing(bool ofTheRun)
    {
        var host = Host();
        host.Gate.IgnoreTheToken();
        var (runId, root) = await StartAsync(host);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Drain, ofTheRun ? AgentControlScope.Run(runId) : AgentControlScope.Execution(root)));
        var members = (await host.SlotsAsync(runId)).Count;

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");

        Assert.Equal(AgentRerunOutcome.Draining, result.Outcome);
        Assert.Null(result.RerunId);
        Assert.Equal(members, (await host.SlotsAsync(runId)).Count);
        Assert.False((await JobAsync(host, root)).CancelRequested);
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested));
        await ReleaseAsync(host, runId, members: members + 1);
        await host.DrainAsync();
        Assert.Equal(1, RunsOf(host, "Work"));
    }

    [Fact]
    public async Task UnderARevoke_TheRerunIsAllowed_AndRunsTheNode()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Run(runId)));

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(2, RunsOf(host, "Work"));
    }

    [Fact]
    public async Task AnExecutionRevokeOfTheNode_HoldsForItsRerun_AndDeniesTheEffectTheRerunProposes()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host, new RerunState(0, Propose: true));
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Execution(root)) with { Capability = "payments.refund" });

        var result = await host.Operator.RerunAsync(root, Actor, "again, without refunds");
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "revoked"), (decision.Decision!.Value, decision.ReasonCode!));
        Assert.Equal(result.RerunId, decision.ActionId);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.StartsWith("denied", run.State.GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task AnExecutionRevokeOfTheNode_HoldsForItsRerun_AfterTheRerunWasHeldAndResumed()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host, new RerunState(0, Propose: true));
        var disable = await host.Operator.ApplyControlAsync(Control(ControlVerb.Disable, AgentControlScope.Run(runId)));
        await host.Operator.RerunAsync(root, Actor, "again, without refunds");
        await host.DrainAsync();
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Revoke, AgentControlScope.Execution(root)) with { Capability = "payments.refund" });

        await host.Operator.LiftControlAsync(disable.ControlId, Actor);
        await host.DrainAsync();

        Assert.Equal(2, RunsOf(host, "Work"));
        Assert.Empty(host.Ledger.Calls);
        var decision = Assert.Single(await RecordsAsync(host, runId, GovernanceRecordKind.EffectDecision));
        Assert.Equal((GovernanceDecision.Deny, "revoked"), (decision.Decision!.Value, decision.ReasonCode!));
    }

    [Fact]
    public async Task AnExecutionCancelAppliedAfterTheRequest_EndsTheRunCancelled_AndTheNodeDoesNotRunAgain()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(root)));
        await host.DrainAsync();

        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(1, RunsOf(host, "Work"));
        Assert.Equal(0, RunsOf(host, "Finish"));
    }

    [Fact]
    public async Task AnExecutionCancelAppliedWhileTheRerunRuns_CancelsTheRerun()
    {
        var host = Host();
        host.Gate.HonorTheToken().HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var result = await host.Operator.RerunAsync(root, Actor, "stuck");
        await host.DrainAsync();
        Assert.Equal(JobState.Leased, (await JobAsync(host, result.RerunId!.Value)).State);

        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Execution(root)));
        await host.DrainAsync();

        Assert.Equal(JobState.Cancelled, (await JobAsync(host, result.RerunId.Value)).State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(0, RunsOf(host, "Finish"));
    }

    [Fact]
    public async Task AnOperatorHostThatDoesNotRegisterTheAgent_Throws_AndChangesNothing()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);
        var services = new ServiceCollection();
        services.UseAgents(agents =>
        {
            AgentTestHost.AllowEverything(agents.Controls);
            agents.Add<CamelAgent>(o => o.Json(CamelTestJson.Default));
        });
        var elsewhere = new BackWaveOperator(host.Harness.Store, host.Harness.Client.Clock).Agents(services.BuildServiceProvider());

        await Assert.ThrowsAsync<InvalidOperationException>(() => elsewhere.RerunAsync(root, Actor, "stuck").AsTask());
        Assert.Single(await host.SlotsAsync(runId));
        Assert.False((await JobAsync(host, root)).CancelRequested);
        Assert.Empty(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested));

        await host.Operator.RerunAsync(root, Actor, "stuck");
        await Assert.ThrowsAsync<InvalidOperationException>(() => elsewhere.RerunAsync(root, "bob", "still stuck").AsTask());
        Assert.DoesNotContain(await RecordsAsync(host, runId, GovernanceRecordKind.RerunRequested), r => r.Actor == "bob");
    }

    [Fact]
    public async Task TheRerunGate_DeniesByDefault_AndChangesNothing()
    {
        var host = new AgentTestHost();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.Operator.RerunAsync(root, Actor, "stuck").AsTask());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.Operator.RerunRunAsync(runId, Actor, "stuck").AsTask());

        Assert.Single(await host.SlotsAsync(runId));
        Assert.False((await JobAsync(host, root)).CancelRequested);
    }

    [Fact]
    public async Task ARunLevelRerun_RerunsEveryInFlightExecution()
    {
        var host = Host();
        host.Gate.HonorTheToken();
        var (runId, root) = await StartAsync(host);

        var results = await host.Operator.RerunRunAsync(runId, Actor, "stuck");
        await host.DrainAsync();

        var result = Assert.Single(results);
        Assert.Equal((root, AgentRerunOutcome.Requested), (result.ExecutionId, result.Outcome));
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(await host.Operator.RerunRunAsync(runId, Actor, "done"));
        Assert.Empty(await host.Operator.RerunRunAsync(Guid.NewGuid(), Actor, "unknown"));
    }

    [Fact]
    public async Task AnExecutionThatHasNotStarted_OrDoesNotExist_IsNotRerun()
    {
        var host = Host();
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;

        Assert.Equal(AgentRerunOutcome.NotStarted, (await host.Operator.RerunAsync(root, Actor, "early")).Outcome);
        Assert.Equal(AgentRerunOutcome.NotFound, (await host.Operator.RerunAsync(Guid.NewGuid(), Actor, "unknown")).Outcome);
        Assert.Single(await host.SlotsAsync(runId));
        Assert.Equal(JobState.Scheduled, (await JobAsync(host, root)).State);
    }
}
