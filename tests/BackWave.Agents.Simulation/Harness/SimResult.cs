using BackWave.Agents.Simulation.Invariants;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// What a simulation checks. The ones before <see cref="SlotsAgreeWithRun"/> are the run invariants, each broken by a store
/// sabotage; the rest are checks of the reads and the harness's own guards.
/// </summary>
internal enum InvariantId
{
    SingleCommit,
    ContinuationNotLost,
    NoWorkAfterTerminalOrCancel,
    WaitingNeedsNoWorker,
    SignalNotLost,
    NoOverwrite,
    NoSilentStuck,
    MarkedRunKeepsNoLiveSlot,

    /// <summary>
    /// The slots the monitor lists disagree with the node executions the run read shows. Both read the same store, so
    /// no store sabotage splits them; a test drops a listed slot instead.
    /// </summary>
    SlotsAgreeWithRun,

    /// <summary>A run that went quiet reads a node execution count other than the executions its history lists.</summary>
    NodeCountMatchesHistory,

    SummaryAgreesWithRun,

    WalkAgreesWithFullRead,

    /// <summary>After a step, a handler was neither done nor parked on a call or gate the harness owns.</summary>
    HandlerNotParked,

    /// <summary>The loop took more steps than its cap without going quiet.</summary>
    RunawayEventLoop,

    /// <summary>A store call, a client, or the operator threw where nothing should.</summary>
    UnexpectedException,
}

/// <param name="Subject">What the violation is about, such as a slot's lineage path or a run, so a minimized plan keeps the same bug.</param>
internal sealed record Violation(InvariantId Invariant, string Subject, string Detail, DateTimeOffset At)
{
    public override string ToString() => $"{Invariant} at {At:O}: {Detail}";
}

/// <summary>A crash the run applied: what the attempt was doing, where it stopped, and how.</summary>
internal sealed record RealizedCrash(SlotKind Kind, FaultPoint Point, CrashKind Crash);

/// <param name="Realized">The plan of the run: its scenario and every fault entry it applied. It replays to the same run.</param>
/// <param name="Hash">The SHA-256 of the trace.</param>
/// <param name="Runs">Each run's status when the simulation ended, in start order.</param>
internal sealed record SimResult(
    AgentFaultPlan Realized,
    string Hash,
    int Steps,
    Violation? Violation,
    IReadOnlyList<string> Vetoes,
    IReadOnlyList<AgentRun?> Runs,
    IReadOnlyList<string> TraceTail,
    IReadOnlyList<string>? Trace)
{
    public IReadOnlyList<RealizedCrash> Crashes { get; init; } = [];

    /// <summary>The store as an observer read it once the run ended.</summary>
    public Snapshot? Final { get; init; }

    public SimRecord Record { get; init; } = new();

    public IReadOnlyDictionary<Guid, RunSummaryValues> SummariesAtQuiescence { get; init; } = new Dictionary<Guid, RunSummaryValues>();

    /// <summary>When each run began its wait at quiescence, as its live projection reads it, or null when it did not wait.</summary>
    public IReadOnlyDictionary<Guid, DateTimeOffset?> WaitingSinceAtQuiescence { get; init; } = new Dictionary<Guid, DateTimeOffset?>();

    public IReadOnlyDictionary<Guid, RunSummaryValues> Summaries { get; init; } = new Dictionary<Guid, RunSummaryValues>();

    public override string ToString()
        => $"{Violation?.ToString() ?? "green"} after {Steps} steps, {Realized.FaultMap.Count} faults, hash {Hash[..12]}"
           + (Violation is null ? "" : "\n" + string.Join("\n", TraceTail));
}
