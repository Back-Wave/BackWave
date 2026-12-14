namespace BackWave.Agents.Simulation.Plan;

/// <summary>
/// The places in one slot attempt where a crash can stop its process, in the order an attempt reaches them:
/// from the slot's start, through its reads, its scripted call, its writes, and its append, to the pump's
/// outcome write and the loss of that write's ack. A control sweep reaches its start, the point after each
/// page it swept, and the two outcome-write points.
/// </summary>
internal enum FaultPoint
{
    SlotStart,
    AfterParentRead,
    AfterControlRead,
    AfterInboxDecision,
    BeforeStateRead,
    InCall,
    AfterCall,
    AfterStatePut,
    BeforeAppend,
    AfterAppend,

    /// <summary>A control sweep finished a page and asks for the next. Its key's path names the page.</summary>
    AfterSweepPage,
    BeforeOutcomeWrite,
    OutcomeAckLost,
}

/// <summary>How a crash stops a process.</summary>
internal enum CrashKind
{
    /// <summary>The process dies. Its node comes back only as a new process.</summary>
    Kill,

    /// <summary>The process pauses: no heartbeat and no pump until it resumes, then it goes on where it stopped.</summary>
    Zombie,
}

/// <summary>Which crash kinds the harness can apply at each fault point.</summary>
internal static class FaultLegality
{
    /// <summary>
    /// The harness awaits the pump, so it can pause a process inside a handler but not inside the pump's own
    /// outcome write. A kill there models the lost write or the lost ack.
    /// </summary>
    private static readonly HashSet<(FaultPoint, CrashKind)> Illegal =
    [
        (FaultPoint.BeforeOutcomeWrite, CrashKind.Zombie),
        (FaultPoint.OutcomeAckLost, CrashKind.Zombie),
    ];

    public static bool IsLegal(FaultPoint point, CrashKind kind) => !Illegal.Contains((point, kind));
}
