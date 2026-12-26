namespace BackWave.Storage;

internal sealed record PurgeWindow(DateTimeOffset TerminalAt, long Sequence)
{
    public static readonly PurgeWindow Start = new(DateTimeOffset.MinValue, 0);
}

internal sealed record PurgeWalk(PurgeWindow From, DateTimeOffset LatestCutoff, int Stalls, DateTimeOffset? WrappedCutoff)
{
    public const int StalledCallsBeforeTakeover = 1_000;

    public static readonly PurgeWalk Initial = new(PurgeWindow.Start, DateTimeOffset.MinValue, 0, null);

    public bool Leads(DateTimeOffset cutoff) => cutoff >= LatestCutoff || Stalls >= StalledCallsBeforeTakeover;

    public PurgeWalk Next(DateTimeOffset cutoff, PurgeWindow? movingEnd, bool batchFilled)
    {
        if (Leads(cutoff))
        {
            var wraps = !batchFilled && movingEnd is null;
            return new PurgeWalk(
                batchFilled ? From : movingEnd ?? PurgeWindow.Start, cutoff, 0, wraps ? cutoff : WrappedCutoff ?? cutoff);
        }
        return batchFilled || movingEnd is null ? this with { Stalls = Stalls + 1 } : this with { From = movingEnd, Stalls = 0 };
    }

    public PurgeWalkStatus ToStatus(TerminalStateClass stateClass) => new()
    {
        StateClass = stateClass,
        WrappedCutoff = WrappedCutoff,
        Position = From.TerminalAt == PurgeWindow.Start.TerminalAt ? null : From.TerminalAt,
    };
}
