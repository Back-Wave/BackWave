using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

/// <summary>
/// The store as an observer reads it after a step: every run's slots, outputs, named state, holds, and inbox, over all
/// its segments.
/// </summary>
internal sealed record Snapshot(DateTimeOffset Now, IReadOnlyList<RunView> Runs)
{
    public RunView? RunOf(Guid slotId) => Runs.FirstOrDefault(run => run.Slots.ContainsKey(slotId));
}

/// <param name="Index">The run's place in the scenario.</param>
/// <param name="Segments">The run's segments in roll-over order, the first with the run's id.</param>
/// <param name="Slots">
/// Each slot, with the output a read of the store returns for it, and, for a segment's root, the output its segment
/// continues from.
/// </param>
/// <param name="Outputs">The raw output a read returns for each succeeded slot.</param>
/// <param name="States">
/// The content a read returns for each state address an output names, by segment and address. An output's states are
/// read in its slot's segment, and a roll-over's in the segment it rolled over into.
/// </param>
internal sealed record RunView(
    int Index,
    Guid RunId,
    IReadOnlyList<Guid> Segments,
    AgentSeed Seed,
    string StartNode,
    IReadOnlyDictionary<Guid, RunSlot> Slots,
    IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>> Outputs,
    IReadOnlyDictionary<(Guid Segment, string Address), ReadOnlyMemory<byte>?> States,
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
        SlotOutput.RolledOver rolled => StatesOf(rolled.Resume),
        _ => [],
    };
}
