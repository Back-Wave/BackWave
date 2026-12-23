using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

public sealed class WalkStartTests
{
    public static TheoryData<ulong> Seeds() => [.. Battery.Seeds];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task UnderPurges_AReadFromEveryEarlierWalkStart_ReadsWhatAReadOfTheWholeRunReads(ulong seed)
    {
        var result = await AgentSimulation.CheckWalksUnderPurgesAsync(AgentScenario.Generate(seed));

        Assert.True(result.Violation is null, result.ToString());
    }
}
