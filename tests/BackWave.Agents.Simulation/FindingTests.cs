using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

/// <summary>
/// Minimized plans of bugs the harness found and that are not fixed yet. Each fails until its fix lands, then
/// moves to <see cref="RegressionTests"/>.
/// </summary>
public sealed class FindingTests
{
    /// <summary>
    /// A control committed at t holds at every node start from t + 5 s, but a waiting slot that reads a
    /// disable or a quarantine asks the inbox to hold and gets back the slot's earlier decision instead, so
    /// it runs its node while the control holds the run.
    /// <list type="bullet">
    /// <item><c>retry-runs-its-claimed-signal</c>: attempt 1 of r3/next/next claims r3-k1 and dies after its
    /// append; a disable commits at 19.9 s; attempt 2 runs Collect with r3-k1 at 37.7 s.</item>
    /// <item><c>zombie-runs-the-claim-of-its-retry</c>: attempt 1 of r2/next pauses after its parent read;
    /// attempt 2 claims r2-k0 and commits; a disable commits at 72.4 s; attempt 1 resumes at 85.2 s, reads
    /// the disable, and runs Collect with attempt 2's claim.</item>
    /// <item><c>retry-runs-its-timeout</c>: an earlier attempt of r2/next/next/next/next times out; a
    /// quarantine commits; attempt 3 runs Collect on the timeout 8.6 s into the quarantine.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("finding-hold-retry-runs-its-claimed-signal")]
    [InlineData("finding-hold-zombie-runs-the-claim-of-its-retry")]
    [InlineData("finding-hold-retry-runs-its-timeout")]
    public async Task AWaitingSlotThatReadsAHoldingControl_RunsNoNodeOnAnEarlierDecision(string fixture)
        => await AssertGreenAsync(fixture);

    /// <summary>
    /// A node pauses inside r0/next attempt 1 past its lease, resumes, and claims attempt 2 of the same job
    /// while attempt 1 still runs. When a heartbeat then reports the lease lost, the deterministic pump finds
    /// two executions of the job and throws, where the hosted Worker Group keys executions by job and keeps one.
    /// </summary>
    [Fact]
    public async Task ADeterministicPumpThatReclaimsAJobItStillRuns_AbandonsTheLostExecutionWithoutThrowing()
        => await AssertGreenAsync("finding-pump-reclaims-a-job-it-still-runs");

    private static async Task AssertGreenAsync(string fixture)
    {
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".json")));

        var result = await AgentSimulation.ReplayAsync(plan);

        Assert.True(result.Violation is null, result.ToString());
    }
}
