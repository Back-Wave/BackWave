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
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "regression-hold-keeps-an-earlier-attempts-successor-held.json")));

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.True(result.Violation is null, result.ToString());
        var trace = result.Trace!.ToList();
        var lifted = trace.FindIndex(line => line.EndsWith("operator ended Disable r0 = Lifted", StringComparison.Ordinal));
        var successorStarts = trace.FindIndex(line => line.Contains("r0/next attempt 1 on", StringComparison.Ordinal));
        Assert.InRange(lifted, 0, successorStarts);
        Assert.Equal(AgentRunStatus.Completed, result.Runs[0]!.Status);
    }
}
