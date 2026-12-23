using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

public sealed class CoverageTests
{
    [Fact]
    public async Task TheBattery_CrashesEveryKindOfAttemptAtEveryPointItReaches_ByKillAndByPause()
    {
        var crashes = new List<RealizedCrash>();
        foreach (var seed in Battery.Seeds)
        {
            crashes.AddRange((await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed))).Crashes);
        }

        var tally = CrashCoverage.Tally(crashes);

        Assert.True(CrashCoverage.Cells.All(tally.ContainsKey), CrashCoverage.Table(tally));
    }
}
