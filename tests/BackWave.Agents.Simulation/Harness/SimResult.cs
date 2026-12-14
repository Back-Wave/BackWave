using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>What a simulation checks. The first seven are the run invariants; the rest are the harness's own guards.</summary>
internal enum InvariantId
{
    SingleCommit,
    ContinuationNotLost,
    NoWorkAfterTerminalOrCancel,
    WaitingNeedsNoWorker,
    SignalNotLost,
    NoOverwrite,
    NoSilentStuck,

    /// <summary>After a step, a handler was neither done nor parked on a call or gate the harness owns.</summary>
    HandlerNotParked,

    /// <summary>The loop took more steps than its cap without going quiet.</summary>
    RunawayEventLoop,

    /// <summary>A store call, a client, or the operator threw where nothing should.</summary>
    UnexpectedException,
}

internal sealed record Violation(InvariantId Invariant, string Detail, DateTimeOffset At)
{
    public override string ToString() => $"{Invariant} at {At:O}: {Detail}";
}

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
    public override string ToString()
        => $"{Violation?.ToString() ?? "green"} after {Steps} steps, {Realized.FaultMap.Count} faults, hash {Hash[..12]}"
           + (Violation is null ? "" : "\n" + string.Join("\n", TraceTail));
}
