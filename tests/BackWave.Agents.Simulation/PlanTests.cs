using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Storage;

namespace BackWave.Agents.Simulation;

public sealed class PlanTests
{
    [Fact]
    public void APlan_ReadsBackFromItsJson_WithEveryKindOfEntry()
    {
        var plan = new AgentFaultPlan(
            AgentScenario.Generate(7),
            [
                new CrashFault("r0/next", 1, FaultPoint.AfterCall, CrashKind.Zombie, TimeSpan.FromSeconds(40)),
                new CrashFault("r1/next/branch:a", 2, FaultPoint.OutcomeAckLost, CrashKind.Kill, null),
                new CallFault("r0", 1, 0, 4, TimeSpan.FromSeconds(3)),
                new SignalFault(TimeSpan.FromSeconds(70), 2, "r2-k0", "r2-k0"),
                new ControlFault(TimeSpan.FromSeconds(90), 0, ControlVerb.Quarantine, TimeSpan.FromSeconds(30)),
                new RestartFault(TimeSpan.FromSeconds(100), 1),
            ]);

        var json = plan.ToJson();
        var read = AgentFaultPlan.FromJson(json);

        Assert.Equal(plan.Scenario.Runs, read.Scenario.Runs);
        Assert.Equal(plan.FaultMap, read.FaultMap);
        Assert.Equal(json, read.ToJson());
    }

    [Fact]
    public async Task ASeedThatDrawsTwoSignalsWithOneKeyAtOneInstant_RunsBothSignals()
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(6007));

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal(2, result.Record.Signals.Count(signal => signal is { Run: 2, DedupeKey: "r2-k0" }));
    }

    [Fact]
    public async Task TheMinimizer_FindsTheTwoEntriesThatTogetherReproduce()
    {
        var entries = Enumerable.Range(0, 20).ToList();

        var minimal = await Minimizer.MinimizeAsync(entries, candidate => Task.FromResult(candidate.Contains(3) && candidate.Contains(17)), budget: 200);

        Assert.Equal([3, 17], minimal);
    }

    [Fact]
    public async Task TheMinimizer_ReturnsTheInputWhenNoSmallerListReproduces()
    {
        var entries = Enumerable.Range(0, 6).ToList();

        var minimal = await Minimizer.MinimizeAsync(entries, candidate => Task.FromResult(candidate.Count == entries.Count), budget: 200);

        Assert.Equal(entries, minimal);
    }

    [Fact]
    public async Task TheMinimizer_TriesNoMoreCandidatesThanItsBudget()
    {
        var tries = 0;

        var minimal = await Minimizer.MinimizeAsync(
            Enumerable.Range(0, 64).ToList(), candidate => { tries++; return Task.FromResult(candidate.Contains(5)); }, budget: 4);

        Assert.Equal(4, tries);
        Assert.Contains(5, minimal);
    }
}
