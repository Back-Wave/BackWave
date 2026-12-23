namespace BackWave.Agents.Simulation.Plan;

/// <summary>
/// The places in one slot attempt where a crash can stop its process, in the order an attempt reaches them:
/// from the slot's start, through its reads, its scripted call, its writes, and its append, to the pump's
/// outcome write and the loss of that write's ack. A control sweep reaches its start, the point after each
/// page it swept, the point after each run segment a cancel sweep marked, and the two outcome-write points.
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

    /// <summary>
    /// A cancel sweep marked a run segment cancelled and has not yet cancelled the segment's live slots. Its key's
    /// path names the mark.
    /// </summary>
    AfterSegmentMark,
    BeforeOutcomeWrite,
    OutcomeAckLost,
}

/// <summary>How a crash stops a process, or fails the attempt it runs.</summary>
internal enum CrashKind
{
    /// <summary>The process dies. Its node comes back only as a new process.</summary>
    Kill,

    /// <summary>The process pauses: no heartbeat and no pump until it resumes, then it goes on where it stopped.</summary>
    Zombie,

    /// <summary>
    /// The attempt throws, as when the store connection drops between two writes. The process lives, and the retry
    /// policy schedules the next attempt.
    /// </summary>
    Fail,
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

    /// <summary>A failure is thrown only between a sweep's mark of a run segment and the cancels of the segment's slots.</summary>
    public static bool IsLegal(FaultPoint point, CrashKind kind)
        => kind == CrashKind.Fail ? point == FaultPoint.AfterSegmentMark : !Illegal.Contains((point, kind));
}
