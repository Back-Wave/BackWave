using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

public sealed class DeterminismTests
{
    public static TheoryData<ulong> Seeds() => [.. Battery.Seeds];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task ASeed_AndAReplayOfItsRealizedPlan_TraceTheSameRun(ulong seed)
    {
        var generated = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed));
        var replayed = await AgentSimulation.ReplayAsync(generated.Realized);

        Assert.Equal(generated.Hash, replayed.Hash);
    }

    [Fact]
    public async Task AHandlerThatAwaitsATaskTheHarnessDoesNotOwn_FailsTheParkedGuard()
    {
        var scenario = new AgentScenario(1, Nodes: 2, PoolSize: 1, TimeSpan.FromMinutes(1), [new RunStart(SimAgentKind.ForeignAwait, 1)]);

        var result = await AgentSimulation.ReplayAsync(new AgentFaultPlan(scenario, []));

        Assert.Equal(InvariantId.HandlerNotParked, result.Violation?.Invariant);
        Assert.Contains("r0 attempt 1", result.Violation!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANodeThatWritesARandomValue_GivesTwoRunsOfOnePlanTwoHashes()
    {
        var scenario = new AgentScenario(1, Nodes: 2, PoolSize: 1, TimeSpan.FromMinutes(1), [new RunStart(SimAgentKind.RandomState, 1)]);
        var plan = new AgentFaultPlan(scenario, []);

        var first = await AgentSimulation.ReplayAsync(plan);
        var second = await AgentSimulation.ReplayAsync(plan);

        Assert.Null(first.Violation);
        Assert.NotEqual(first.Hash, second.Hash);
    }
}
