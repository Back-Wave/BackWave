namespace BackWave.Storage;

internal sealed record PurgeWindow(DateTimeOffset TerminalAt, long Sequence)
{
    public static readonly PurgeWindow Start = new(DateTimeOffset.MinValue, 0);
}

// The moving window's walk over the jobs of one class past the cutoff, as the store keeps it: where the next window
// starts, the cutoff of the last call that led it, and how many calls in a row could not move it. Every store instance
// and node reads and moves the same walk, so a restart or a new node goes on from where the last call left it.
//
// Worker groups that share a store sweep one class with their own cutoffs. A call reads its window only up to its own
// cutoff, so the walk passes a job only on a call that can judge it due. Only a call with the latest cutoff, the
// lead, starts the walk over, because a call with an earlier cutoff finds nothing once the walk has passed
// that cutoff, and starting over there would keep the walk from the jobs a later cutoff makes due. When the lead stops
// sweeping (its group is gone, or its retention got longer), the other calls find the walk stalled; after MaxStalls
// such calls in a row the next call takes the lead with its own cutoff.
internal sealed record PurgeWalk(PurgeWindow From, DateTimeOffset LatestCutoff, int Stalls)
{
    // Calls that do not lead and do not move the walk, in a row, before one takes the lead. A lead that still sweeps
    // moves the walk or resets the count on each of its calls, so this is the most calls of other cutoffs that may fall
    // between two calls of the lead.
    public const int MaxStalls = 1_000;

    public static readonly PurgeWalk Initial = new(PurgeWindow.Start, DateTimeOffset.MinValue, 0);

    public bool Leads(DateTimeOffset cutoff) => cutoff >= LatestCutoff || Stalls >= MaxStalls;

    // The walk after a call that read the window from From up to the cutoff. movingEnd is the last job of a full
    // window, or null when fewer jobs than a window are left up to the cutoff. A call that fills its batch may have left
    // due jobs in the window, so it keeps the walk where it is.
    public PurgeWalk Next(DateTimeOffset cutoff, PurgeWindow? movingEnd, bool batchFilled)
    {
        if (Leads(cutoff))
        {
            return new PurgeWalk(batchFilled ? From : movingEnd ?? PurgeWindow.Start, cutoff, 0);
        }
        return batchFilled || movingEnd is null ? this with { Stalls = Stalls + 1 } : this with { From = movingEnd, Stalls = 0 };
    }
}
