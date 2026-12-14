using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

public sealed class BatteryTests
{
    public static TheoryData<ulong> Seeds() => [.. Battery.Seeds];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task ASeed_KeepsEveryRunInvariant(ulong seed)
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed));

        Assert.True(result.Violation is null, result.ToString());
    }
}
