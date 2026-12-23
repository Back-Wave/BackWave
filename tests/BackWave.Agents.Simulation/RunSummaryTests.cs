using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Invariants;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation;

public sealed class RunSummaryTests
{
    private const string LastSlotOfR1 = "r1/next/join/next/next";

    private static readonly TimeSpan PauseForAPassToReadR1Running = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan KilledNodeRestartsAfter = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task AnOutcomeAckLostOnARunsLastSlot_LeavesItsRowStaleUntilTheStaleWindow_AndOnePassAfterItConverges()
    {
        var plan = new AgentFaultPlan(
            AgentScenario.Generate(1),
            [
                new CrashFault(LastSlotOfR1, 1, FaultPoint.AfterParentRead, CrashKind.Zombie, PauseForAPassToReadR1Running),
                new CrashFault(LastSlotOfR1, 1, FaultPoint.OutcomeAckLost, CrashKind.Kill, KilledNodeRestartsAfter),
            ]);

        var result = await AgentSimulation.ReplayAsync(plan, refreshEachStep: true);

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal(
            [
                new RealizedCrash(SlotKind.Delayed, FaultPoint.AfterParentRead, CrashKind.Zombie),
                new RealizedCrash(SlotKind.Delayed, FaultPoint.OutcomeAckLost, CrashKind.Kill),
            ],
            result.Crashes);
        var r1 = result.Runs[1]!;
        Assert.Equal(AgentRunStatus.Completed, r1.Status);
        var stale = result.SummariesAtQuiescence[r1.RunId];
        Assert.Equal(((int)AgentRunStatus.Running, (int?)null, (DateTimeOffset?)null), (stale.Status, stale.WaitReason, stale.EndedAt));
        var converged = result.Summaries[r1.RunId];
        Assert.Equal(((int)AgentRunStatus.Completed, r1.EndedAt), (converged.Status, converged.EndedAt));
        foreach (var (run, index) in result.Runs.Select((run, index) => (run!, index)).Where(pair => pair.index != 1))
        {
            Assert.Null(SummaryAgreement.Check(
                index, run, result.WaitingSinceAtQuiescence.GetValueOrDefault(run.RunId), result.SummariesAtQuiescence.GetValueOrDefault(run.RunId)));
        }
    }

    [Fact]
    public async Task ARowThatDisagreesWithItsRun_IsAViolation()
    {
        var result = await AgentSimulation.ReplayAsync(new AgentFaultPlan(AgentScenario.Generate(1), []));
        var run = result.Runs[0]!;
        var row = result.Summaries[run.RunId];

        Assert.Null(result.Violation);
        Assert.Equal((AgentRunStatus.Completed, (DateTimeOffset?)null), (run.Status, row.WaitingSince));
        Assert.Null(SummaryAgreement.Check(0, run, null, row));
        foreach (var disagreeing in new[]
                 {
                     row with { Status = (int)AgentRunStatus.Running }, row with { NodeExecutions = row.NodeExecutions - 1 }, row with { WaitingSince = run.StartedAt },
                     row with { Principal = "someone else" }, row with { Subject = null },
                 })
        {
            Assert.Equal(InvariantId.SummaryAgreesWithRun, SummaryAgreement.Check(0, run, null, disagreeing)?.Invariant);
        }
        Assert.Equal(InvariantId.SummaryAgreesWithRun, SummaryAgreement.Check(0, run, run.StartedAt, row)?.Invariant);
        Assert.Equal(InvariantId.SummaryAgreesWithRun, SummaryAgreement.Check(0, run, null, null)?.Invariant);
    }
}
