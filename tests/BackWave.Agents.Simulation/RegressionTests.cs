using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation;

/// <summary>Minimized plans of Agents bugs the harness found with no sabotage. Each stays green once its fix lands.</summary>
public sealed class RegressionTests
{
    /// <summary>
    /// Attempt 1 of r0's first slot appends r0/next, due now, and dies before its outcome write. A disable lands.
    /// Attempt 2 holds the run with the same successor id. No worker takes r0/next until the disable is lifted.
    /// </summary>
    [Fact]
    public async Task AHoldAfterAnEarlierAttemptAppended_KeepsItsSuccessorUntilTheDisableIsLifted()
    {
        var result = await ReplayGreenAsync("regression-hold-keeps-an-earlier-attempts-successor-held");

        var trace = result.Trace!.ToList();
        var lifted = trace.FindIndex(line => line.EndsWith("operator ended Disable r0 = Lifted", StringComparison.Ordinal));
        var successorStarts = trace.FindIndex(line => line.Contains("r0/next attempt 1 on", StringComparison.Ordinal));
        Assert.InRange(lifted, 0, successorStarts);
        Assert.Equal(AgentRunStatus.Completed, result.Runs[0]!.Status);
    }

    /// <summary>
    /// A control committed at t holds at every node start from t + 5 s, so a waiting slot that reads a disable
    /// or a quarantine runs no node on a decision that it or an earlier attempt took before the hold.
    /// <list type="bullet">
    /// <item><c>retry-runs-its-claimed-signal</c>: attempt 1 of r3/next/next claims r3-k1 and dies after its
    /// append; a disable commits at 19.9 s; attempt 2 must not run Collect with r3-k1.</item>
    /// <item><c>zombie-runs-the-claim-of-its-retry</c>: attempt 1 of r2/next pauses after its parent read;
    /// attempt 2 claims r2-k0 and commits; a disable commits at 72.4 s; attempt 1 resumes at 85.2 s and must
    /// not run Collect with attempt 2's claim.</item>
    /// <item><c>retry-runs-its-timeout</c>: an earlier attempt of r2/next/next/next/next times out; a
    /// quarantine commits; attempt 3 must not run Collect on the timeout inside the quarantine.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("regression-hold-retry-runs-its-claimed-signal")]
    [InlineData("regression-hold-zombie-runs-the-claim-of-its-retry")]
    [InlineData("regression-hold-retry-runs-its-timeout")]
    public async Task AWaitingSlotThatReadsAHoldingControl_RunsNoNodeOnAnEarlierDecision(string fixture)
        => await ReplayGreenAsync(fixture);

    /// <summary>
    /// A node pauses inside r0/next attempt 1 past its lease, resumes, and claims attempt 2 of the same job
    /// while attempt 1 still runs. When a heartbeat then reports the lease lost, the deterministic pump abandons
    /// the lost execution and keeps the new one, as the hosted Worker Group does.
    /// </summary>
    [Fact]
    public async Task ADeterministicPumpThatReclaimsAJobItStillRuns_AbandonsTheLostExecutionWithoutThrowing()
        => await ReplayGreenAsync("regression-pump-reclaims-a-job-it-still-runs");

    private static async Task<SimResult> ReplayGreenAsync(string fixture)
    {
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".json")));

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.True(result.Violation is null, result.ToString());
        return result;
    }
}
