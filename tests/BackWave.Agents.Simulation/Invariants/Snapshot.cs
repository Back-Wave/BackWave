using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

/// <summary>The store as an observer reads it after a step: every run's slots, outputs, named state, holds, and inbox.</summary>
internal sealed record Snapshot(DateTimeOffset Now, IReadOnlyList<RunView> Runs)
{
    public RunView? RunOf(Guid slotId) => Runs.FirstOrDefault(run => run.Slots.ContainsKey(slotId));
}

/// <param name="Index">The run's place in the scenario.</param>
/// <param name="Slots">Each slot, with the output a read of the store returns for it.</param>
/// <param name="Outputs">The raw output a read returns for each succeeded slot.</param>
/// <param name="States">The content a read returns for each state address an output names, by address.</param>
internal sealed record RunView(
    int Index,
    Guid RunId,
    AgentSeed Seed,
    string StartNode,
    IReadOnlyDictionary<Guid, RunSlot> Slots,
    IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>> Outputs,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>?> States,
    IReadOnlyList<RunHold> Holds,
    IReadOnlyList<InboxSignal> Signals)
{
    /// <summary>The state addresses <paramref name="output"/> names, so each must resolve.</summary>
    public static IEnumerable<StateAddress> StatesOf(SlotOutput? output) => output switch
    {
        SlotOutput.Continued continued => [continued.State],
        SlotOutput.Completed completed => [completed.State],
        SlotOutput.Failed failed => [failed.State],
        SlotOutput.FannedOut fannedOut => [.. fannedOut.Branches.Select(b => b.State), fannedOut.Then.State],
        SlotOutput.Forked forked => [.. forked.Branches.Select(b => b.State), forked.Then.State],
        SlotOutput.Delayed delayed => [delayed.Then.State],
        SlotOutput.Released released => [released.Then.State],
        SlotOutput.Suspended suspended => [suspended.Then.State],
        SlotOutput.Held held => [held.Then.State],
        SlotOutput.Paused paused => StatesOf(paused.Resume),
        _ => [],
    };
}
