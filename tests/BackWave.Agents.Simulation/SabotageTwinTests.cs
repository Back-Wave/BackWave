using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

/// <summary>Each sabotage of the store breaks one run invariant, to prove its check can see the break.</summary>
public sealed class SabotageTwinTests
{
    private const int MinimizeBudget = 200;

    private static readonly Dictionary<Sabotage, InvariantId> Breaks = new()
    {
        [Sabotage.StaleOutputRead] = InvariantId.SingleCommit,
        [Sabotage.RetryAppendDropped] = InvariantId.ContinuationNotLost,
        [Sabotage.CancelNotStored] = InvariantId.NoWorkAfterTerminalOrCancel,
        [Sabotage.WaitWakesEarly] = InvariantId.WaitingNeedsNoWorker,
        [Sabotage.SignalDroppedWithoutHold] = InvariantId.SignalNotLost,
        [Sabotage.OutputOverwritten] = InvariantId.NoOverwrite,
        [Sabotage.WakeUndone] = InvariantId.NoSilentStuck,
        [Sabotage.DecideConsumesAndHolds] = InvariantId.SignalNotLost,
        [Sabotage.ForkBranchDropped] = InvariantId.ContinuationNotLost,
        [Sabotage.StaleBranchRead] = InvariantId.SingleCommit,
        [Sabotage.HoldNotStored] = InvariantId.NoWorkAfterTerminalOrCancel,
        [Sabotage.ScheduledCancelNotStored] = InvariantId.MarkedRunKeepsNoLiveSlot,
        [Sabotage.MarkedSegmentContinues] = InvariantId.MarkedRunKeepsNoLiveSlot,
    };

    /// <summary>
    /// The seeds to search instead of the battery, for a sabotage whose bug no battery seed reaches. A roll-over
    /// continues from a marked segment only when a cancel's sweep marks the segment while the roll-over slot runs,
    /// before its continue.
    /// </summary>
    private static readonly Dictionary<Sabotage, ulong[]> RareSeeds = new()
    {
        [Sabotage.MarkedSegmentContinues] = [2619],
    };

    public static TheoryData<string> Sabotages() => [.. Breaks.Keys.Select(sabotage => sabotage.ToString())];

    [Fact]
    public void EverySabotage_HasATwin_AndEveryInvariantIsBrokenByOne()
    {
        Assert.Equal(Enum.GetValues<Sabotage>().Where(s => s != Sabotage.None).Order(), Breaks.Keys.Order());
        Assert.Equal(Enum.GetValues<InvariantId>().Where(i => i < InvariantId.SlotsAgreeWithRun).Order(), Breaks.Values.Distinct().Order());
    }

    [Theory]
    [MemberData(nameof(Sabotages))]
    public async Task ASabotage_TurnsItsInvariantRedOnASearchedSeed_AndTheMinimizerShrinksItsPlan(string name)
    {
        var sabotage = Enum.Parse<Sabotage>(name);
        var invariant = Breaks[sabotage];
        SimResult? red = null;
        foreach (var seed in RareSeeds.GetValueOrDefault(sabotage) ?? Battery.Seeds)
        {
            var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), sabotage);
            if (result.Violation?.Invariant == invariant)
            {
                red = result;
                break;
            }
        }
        Assert.True(red is not null, RareSeeds.ContainsKey(sabotage)
            ? $"{sabotage} left {invariant} green on seed {string.Join(", ", RareSeeds[sabotage])}. If the scenario changed, sweep for a seed that reaches the race again and update RareSeeds."
            : $"{sabotage} left {invariant} green on every battery seed");

        var minimal = await AgentSimulation.MinimizeAsync(red.Realized, sabotage, red.Violation!, MinimizeBudget);

        Assert.True(minimal.FaultMap.Count < red.Realized.FaultMap.Count, $"{red.Realized.FaultMap.Count} faults did not shrink");
        var replayed = (await AgentSimulation.ReplayAsync(minimal, sabotage)).Violation;
        Assert.Equal((invariant, red.Violation!.Subject), (replayed?.Invariant, replayed?.Subject));
    }

    [Theory]
    [MemberData(nameof(Sabotages))]
    public async Task ACheckedInTwinPlan_IsRedUnderItsSabotage_AndGreenWithoutIt(string name)
    {
        var sabotage = Enum.Parse<Sabotage>(name);
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"sabotage-{name}.json")));

        var sabotaged = await AgentSimulation.ReplayAsync(plan, sabotage);
        var clean = await AgentSimulation.ReplayAsync(plan);

        Assert.Equal(Breaks[sabotage], sabotaged.Violation?.Invariant);
        Assert.True(clean.Violation is null, clean.ToString());
    }
}
