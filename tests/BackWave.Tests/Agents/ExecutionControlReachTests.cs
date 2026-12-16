using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public enum Relation
{
    Self,
    NextSlot,
    PassedThrough,
    HeldSuccessor,
    SlotAfterAHeldSuccessor,
    Rerun,
    SlotAfterARunningRerun,
    SlotAfterARerunThatIgnoresItsToken,
    GovernSlotOfARerunProposal,
    SlotAfterARerunOfAHeldSuccessor,
    JoinOfAFanOut,
    RerunInAChildOfTheStartSlot,
    ChildOfARerunsStartSlot,
    SlotAfterARollOver,
    SlotAfterARollOverAndASignalWait,
    SegmentRootBeforeItsRollOverCommits,
}

public sealed class ExecutionControlReachTests
{
    private const string Actor = "alice";

    public static TheoryData<ControlVerb, Relation> Rows()
    {
        var rows = new TheoryData<ControlVerb, Relation>();
        foreach (var verb in new[] { ControlVerb.Cancel, ControlVerb.Revoke, ControlVerb.Drain, ControlVerb.Disable, ControlVerb.Quarantine })
        {
            foreach (var relation in Enum.GetValues<Relation>()
                         .Where(r => r != Relation.PassedThrough || verb is not (ControlVerb.Cancel or ControlVerb.Revoke))
                         .Where(r => r is not (Relation.RerunInAChildOfTheStartSlot or Relation.ChildOfARerunsStartSlot) || verb != ControlVerb.Drain)
                         .Where(r => r != Relation.SlotAfterARollOverAndASignalWait || verb is not (ControlVerb.Cancel or ControlVerb.Revoke)))
            {
                rows.Add(verb, relation);
            }
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task AnExecutionControl_AppliesToEverySlotThatStandsForTheExecution(ControlVerb verb, Relation relation)
    {
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            agentOptions: relation is Relation.SlotAfterARollOver or Relation.SlotAfterARollOverAndASignalWait or Relation.SegmentRootBeforeItsRollOverCommits
                ? RollOverAfterEveryNode
                : null);
        var apply = (Guid execution) => host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb,
            Scope = AgentControlScope.Execution(execution),
            Actor = Actor,
            Reason = "incident",
        }).AsTask();

        var (runId, reached) = await ArrangeAsync(host, relation, apply);
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        if (relation == Relation.SegmentRootBeforeItsRollOverCommits && verb != ControlVerb.Revoke)
        {
            Assert.DoesNotContain(host.Log.Runs, r => r.Node == nameof(RerunAgent.Finish));
        }
        switch (verb)
        {
            case ControlVerb.Cancel:
                Assert.Equal(AgentRunStatus.Cancelled, run.Status);
                break;
            case ControlVerb.Drain:
                Assert.Equal(AgentRunStatus.Drained, run.Status);
                break;
            case ControlVerb.Disable:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (run.Status, run.Wait?.Reason));
                break;
            case ControlVerb.Quarantine:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Quarantined), (run.Status, run.Wait?.Reason));
                break;
            case ControlVerb.Revoke when relation == Relation.GovernSlotOfARerunProposal:
                Assert.Empty(host.Ledger.Calls);
                var decision = Assert.Single(
                    await host.Harness.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision }));
                Assert.Equal((reached, GovernanceDecision.Deny, "revoked"), (decision.Record.ExecutionId!.Value, decision.Record.Decision!.Value, decision.Record.ReasonCode!));
                break;
            case ControlVerb.Revoke:
                Assert.Contains(RerunAgent.RevokedNote(reached, [AgentControlRules.Every]), host.Log.Notes);
                break;
        }
    }

    [Fact]
    public async Task AnExecutionDrain_EndsTheParentDrained_AndLeavesTheChildRunning()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Gate.HonorTheToken().Proceed().ReleaseOrHonorTheToken();
        var parentRun = await host.Agents.StartAsync<RerunSpawnerAgent, RerunState>(new RerunState(0));
        var root = Assert.Single(await host.SlotsAsync(parentRun)).JobId;
        await host.Harness.RunDueAsync();
        var rerun = await RerunAsync(host, root);
        await host.DrainAsync();
        var childRun = ChildReports.ChildRunId(Next(rerun));
        var childRoot = Assert.Single(await host.SlotsAsync(childRun)).JobId;

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Drain, Scope = AgentControlScope.Execution(root), Actor = Actor, Reason = "incident",
        });
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(parentRun))!.Status);
        Assert.Equal(JobState.Leased, (await JobAsync(host, childRoot)).State);
        await ReleaseAsync(host, childRoot);
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(childRun))!.Status);
    }

    [Fact]
    public async Task AnExecutionCancel_CancelsTheChildOfARerunsStartSlot_WhileTheChildWaitsOnASignal()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Gate.HonorTheToken().Proceed().Proceed();
        var parentRun = await host.Agents.StartAsync<RerunSpawnerAgent, RerunState>(new RerunState(0, Wait: true));
        var root = Assert.Single(await host.SlotsAsync(parentRun)).JobId;
        await host.Harness.RunDueAsync();
        var rerun = await RerunAsync(host, root);
        await host.DrainAsync();
        var childRun = ChildReports.ChildRunId(Next(rerun));
        var child = (await host.Agents.GetRunAsync(childRun))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal), (child.Status, child.Wait?.Reason));

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Execution(root), Actor = Actor, Reason = "incident",
        });
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(childRun))!.Status);
    }

    [Fact]
    public async Task TheDrainStatusOfAnExecution_CountsItsRun_WhileTheRunWaitsInALaterSegment()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, agentOptions: RollOverAfterEveryNode);
        var (runId, root) = await StartAsync(host, new RerunState(0, Wait: true));
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentWaitReason.Signal, 2), (waiting.Wait?.Reason, waiting.Segments.Count));

        Assert.Equal(new AgentDrainStatus(1), await host.Operator.DrainStatusAsync(AgentControlScope.Execution(root)));
    }

    [Fact]
    public async Task AnExecutionCancel_CancelsARunWaitingForAnApprovalInTheSegmentAfterTheNode_BeforeTheApprovalIsAnswered()
    {
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            governance: g => g
                .Effect<IssueRefund, RefundReceipt, RefundHandler>()
                .Policy<IssueRefund>("refund-limit", r => r.Approver is not null ? PolicyDecision.Allow : PolicyDecision.RequireApproval("review")),
            agentOptions: RollOverAfterEveryNode);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        await host.Harness.RunDueAsync();
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentWaitReason.Approval, 2), (waiting.Wait?.Reason, waiting.Segments.Count));

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Execution(waiting.History[0].ExecutionId), Actor = Actor, Reason = "incident",
        });
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Empty(host.Ledger.Calls);
    }

    private static void RollOverAfterEveryNode(Type _, AgentOptions options) => options.Limits(l => l.NodesPerSegment = 1);

    private static async Task<(Guid RunId, Guid Reached)> ArrangeAsync(AgentTestHost host, Relation relation, Func<Guid, Task> apply)
    {
        switch (relation)
        {
            case Relation.Self:
            {
                var (runId, root) = await StartAsync(host, new RerunState(0), run: false);
                await apply(root);
                return (runId, root);
            }
            case Relation.NextSlot:
            {
                host.Gate.IgnoreTheToken();
                var (runId, root) = await StartAsync(host, new RerunState(0));
                await apply(root);
                await ReleaseAsync(host, root);
                return (runId, Next(root));
            }
            case Relation.PassedThrough:
            {
                var (runId, root) = await StartAsync(host, new RerunState(0, Delay: true));
                Assert.Equal(JobState.Succeeded, (await JobAsync(host, Next(root))).State);
                await apply(root);
                return (runId, Next(Next(root)));
            }
            case Relation.HeldSuccessor:
            {
                var (runId, root, disable) = await StartHeldAsync(host);
                await apply(root);
                await host.Operator.LiftControlAsync(disable, Actor);
                return (runId, Next(root));
            }
            case Relation.SlotAfterAHeldSuccessor:
            {
                host.Gate.IgnoreTheToken();
                var (runId, root, disable) = await StartHeldAsync(host);
                await host.Operator.LiftControlAsync(disable, Actor);
                await host.DrainAsync();
                var held = Next(root);
                Assert.Equal(JobState.Leased, (await JobAsync(host, held)).State);
                await apply(root);
                await host.Harness.RunDueAsync();
                await ReleaseAsync(host, held);
                return (runId, Next(held));
            }
            case Relation.Rerun:
            {
                host.Gate.HonorTheToken();
                var (runId, root) = await StartAsync(host, new RerunState(0));
                var rerun = await RerunAsync(host, root);
                await apply(root);
                return (runId, rerun);
            }
            case Relation.SlotAfterARunningRerun or Relation.SlotAfterARerunThatIgnoresItsToken or Relation.GovernSlotOfARerunProposal:
            {
                host.Gate.HonorTheToken();
                if (relation == Relation.SlotAfterARunningRerun)
                {
                    host.Gate.ReleaseOrHonorTheToken();
                }
                else
                {
                    host.Gate.IgnoreTheToken();
                }
                var (runId, root) = await StartAsync(host, new RerunState(0, Propose: relation == Relation.GovernSlotOfARerunProposal));
                var rerun = await RerunAsync(host, root);
                await host.DrainAsync();
                Assert.Equal(JobState.Leased, (await JobAsync(host, rerun)).State);
                await apply(root);
                await host.Harness.RunDueAsync();
                await ReleaseAsync(host, rerun);
                return (runId, Next(rerun));
            }
            case Relation.SlotAfterARerunOfAHeldSuccessor:
            {
                host.Gate.HonorTheToken().ReleaseOrHonorTheToken();
                var (runId, root, disable) = await StartHeldAsync(host);
                await host.Operator.LiftControlAsync(disable, Actor);
                await host.DrainAsync();
                var rerun = await RerunAsync(host, Next(root));
                await host.DrainAsync();
                Assert.Equal(JobState.Leased, (await JobAsync(host, rerun)).State);
                await apply(root);
                await host.Harness.RunDueAsync();
                await ReleaseAsync(host, rerun);
                return (runId, Next(rerun));
            }
            case Relation.JoinOfAFanOut:
            {
                host.Gate.Proceed().ReleaseOrHonorTheToken();
                var (runId, root) = await StartAsync(host, new RerunState(0, FanOut: true));
                var branch = LineageIds.Branch(Next(root), "a");
                Assert.Equal(JobState.Leased, (await JobAsync(host, branch)).State);
                await apply(root);
                await host.Harness.RunDueAsync();
                await ReleaseAsync(host, branch);
                return (runId, LineageIds.Derive(Next(root), LineageIds.Join));
            }
            case Relation.RerunInAChildOfTheStartSlot:
            {
                host.Gate.HonorTheToken();
                var parentRun = await host.Agents.StartAsync<RerunGuardianAgent, RerunState>(new RerunState(0));
                var start = Next(Assert.Single(await host.SlotsAsync(parentRun)).JobId);
                await host.Harness.RunDueAsync();
                await host.Harness.RunDueAsync();
                var childRun = ChildReports.ChildRunId(start);
                Assert.Equal(childRun, (await host.Agents.GetRunAsync(parentRun))!.Wait?.ChildRunId);
                var childRoot = Assert.Single(await host.SlotsAsync(childRun)).JobId;
                await host.Harness.RunDueAsync();
                var rerun = await RerunAsync(host, childRoot);
                await apply(start);
                return (childRun, rerun);
            }
            case Relation.ChildOfARerunsStartSlot:
            {
                host.Gate.HonorTheToken().Proceed().ReleaseOrHonorTheToken();
                var parentRun = await host.Agents.StartAsync<RerunSpawnerAgent, RerunState>(new RerunState(0));
                var root = Assert.Single(await host.SlotsAsync(parentRun)).JobId;
                await host.Harness.RunDueAsync();
                var rerun = await RerunAsync(host, root);
                await host.DrainAsync();
                var childRun = ChildReports.ChildRunId(Next(rerun));
                Assert.Equal(childRun, (await host.Agents.GetRunAsync(parentRun))!.Wait?.ChildRunId);
                var childRoot = Assert.Single(await host.SlotsAsync(childRun)).JobId;
                Assert.Equal(JobState.Leased, (await JobAsync(host, childRoot)).State);
                await apply(root);
                await host.Harness.RunDueAsync();
                await ReleaseAsync(host, childRoot);
                return (childRun, Next(childRoot));
            }
            case Relation.SlotAfterARollOver:
            {
                host.Gate.IgnoreTheToken();
                var (runId, root) = await StartAsync(host, new RerunState(0));
                await apply(root);
                await ReleaseAsync(host, root);
                return (runId, Next(Next(root)));
            }
            case Relation.SlotAfterARollOverAndASignalWait:
            {
                var (runId, root) = await StartAsync(host, new RerunState(0, Wait: true));
                var waiting = (await host.Agents.GetRunAsync(runId))!;
                Assert.Equal((AgentWaitReason.Signal, 2), (waiting.Wait?.Reason, waiting.Segments.Count));
                await apply(root);
                return (runId, Next(Next(root)));
            }
            case Relation.SegmentRootBeforeItsRollOverCommits:
            {
                var (runId, root) = await StartAsync(host, new RerunState(0), run: false);
                var first = await host.RunAttemptWithoutOutcomeAsync("worker");
                await host.Harness.Store.ReportOutcomeAsync(
                    first.Job.JobId, first.WorkerId, first.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: first.Output);
                await host.RunAttemptWithoutOutcomeAsync("killed-worker");
                Assert.Equal(JobState.Scheduled, (await JobAsync(host, Next(Next(root)))).State);
                await apply(root);
                return (runId, Next(Next(root)));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(relation), relation, null);
        }
    }

    private static async Task<(Guid RunId, Guid Root)> StartAsync(AgentTestHost host, RerunState state, bool run = true)
    {
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(state);
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        if (run)
        {
            await host.Harness.RunDueAsync();
        }
        return (runId, root);
    }

    private static async Task<(Guid RunId, Guid Root, Guid Disable)> StartHeldAsync(AgentTestHost host)
    {
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(runId), Actor = Actor, Reason = "hold",
        });
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Paused, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);
        return (runId, root, disable.ControlId);
    }

    private static async Task<Guid> RerunAsync(AgentTestHost host, Guid execution)
    {
        var result = await host.Operator.RerunAsync(execution, Actor, "stuck");
        Assert.Equal(AgentRerunOutcome.Requested, result.Outcome);
        return result.RerunId!.Value;
    }

    private static async Task ReleaseAsync(AgentTestHost host, Guid slot)
    {
        host.Gate.Release.TrySetResult();
        for (var tries = 0; !(await JobAsync(host, slot)).State.IsTerminal(); tries++)
        {
            Assert.True(tries < 500, $"Slot {slot} never ended.");
            await Task.Delay(10);
            await host.Harness.RunDueAsync();
        }
    }

    private static Guid Next(Guid slot) => LineageIds.Derive(slot, LineageIds.Next);

    private static async Task<JobRecord> JobAsync(AgentTestHost host, Guid jobId) => (await host.Harness.Store.GetJobAsync(jobId))!;
}
