namespace BackWave.Storage;

internal sealed record PurgeWindow(DateTimeOffset TerminalAt, long Sequence)
{
    public static readonly PurgeWindow Start = new(DateTimeOffset.MinValue, 0);
}

// Worker groups that share a store sweep one class with their own cutoffs. A call whose moving window finds nothing
// starts the window over only if its cutoff is the latest seen: an earlier cutoff finds nothing once the window has
// passed it, and starting over there would keep the window from ever reaching the jobs the later cutoff makes due.
// A call moves the window only from where it read it, so a call that overlaps another never moves it back.
internal sealed class PurgeWindows
{
    private sealed record Position(PurgeWindow From, DateTimeOffset LatestCutoff);

    private static readonly Position Initial = new(PurgeWindow.Start, DateTimeOffset.MinValue);

    private Position _succeeded = Initial;
    private Position _dead = Initial;

    public PurgeWindow From(TerminalStateClass stateClass) => Slot(stateClass).From;

    public void Move(
        TerminalStateClass stateClass, DateTimeOffset cutoff, PurgeWindow from, PurgeWindow? movingEnd, bool batchFilled)
    {
        ref var slot = ref Slot(stateClass);
        var current = Volatile.Read(ref slot);
        if (current.From != from)
        {
            return;
        }
        var leads = cutoff >= current.LatestCutoff;
        var next = movingEnd is null ? (leads ? PurgeWindow.Start : from) : batchFilled ? from : movingEnd;
        Interlocked.CompareExchange(ref slot, new Position(next, leads ? cutoff : current.LatestCutoff), current);
    }

    private ref Position Slot(TerminalStateClass stateClass)
    {
        if (stateClass == TerminalStateClass.SucceededOrCancelled)
        {
            return ref _succeeded;
        }
        return ref _dead;
    }
}
