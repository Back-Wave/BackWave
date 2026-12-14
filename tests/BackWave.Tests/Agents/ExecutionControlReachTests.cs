using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

/// <summary>How the slot that must apply a control relates to the execution the control names.</summary>
public enum Relation
{
    /// <summary>The slot is the execution, before its node starts.</summary>
    Self,

    /// <summary>The slot after the execution, which was running when the control was applied.</summary>
    NextSlot,

    /// <summary>The slot after a delay that the execution started.</summary>
    PassedThrough,

    /// <summary>The held successor of the execution, which a disable held at its node start.</summary>
    HeldSuccessor,

    /// <summary>The slot after the held successor, which was running when the control was applied.</summary>
    SlotAfterAHeldSuccessor,

    /// <summary>The rerun of the execution, requested before the control.</summary>
    Rerun,

    /// <summary>The slot after the rerun, which was running when the control was applied and honors its token.</summary>
    SlotAfterARunningRerun,

    /// <summary>The slot after the rerun, which was running when the control was applied and ignores its token.</summary>
    SlotAfterARerunThatIgnoresItsToken,

    /// <summary>The governed step of an effect that the rerun proposed.</summary>
    GovernSlotOfARerunProposal,

    /// <summary>The slot after the rerun of the held successor, which was running when the control was applied.</summary>
    RerunOfAHeldSlot,
}

/// <summary>
/// Every execution control applies to every slot that stands for the execution it names: the run ends cancelled
/// or drained, it holds paused or quarantined, or the slot runs with every capability revoked.
/// </summary>
public sealed class ExecutionControlReachTests
{
    private const string Actor = "alice";

    public static TheoryData<ControlVerb, Relation> Rows()
    {
        var rows = new TheoryData<ControlVerb, Relation>();
        foreach (var verb in new[] { ControlVerb.Cancel, ControlVerb.Revoke, ControlVerb.Drain, ControlVerb.Disable, ControlVerb.Quarantine })
        {
            foreach (var relation in Enum.GetValues<Relation>())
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
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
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

    /// <summary>
    /// Builds the relation and applies the control to the execution it names, at the point the relation needs.
    /// Returns the run and the slot whose node start, or governed step, must apply the control.
    /// </summary>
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
            case Relation.RerunOfAHeldSlot:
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
            default:
                throw new ArgumentOutOfRangeException(nameof(relation), relation, null);
        }
    }

    /// <summary>Starts a run and, unless told not to, runs its root slot until it returns or blocks in the gate.</summary>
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

    /// <summary>Starts a run under a disable of the run, so its root slot holds at its node start.</summary>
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

    /// <summary>Lets the gated node return, and runs what is due until <paramref name="slot"/> has ended.</summary>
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
