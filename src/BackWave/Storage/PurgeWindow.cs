namespace BackWave.Storage;

internal sealed record PurgeWindow(DateTimeOffset TerminalAt, long Sequence)
{
    public static readonly PurgeWindow Start = new(DateTimeOffset.MinValue, 0);
}

internal sealed record PurgeWalk(PurgeWindow From, DateTimeOffset LatestCutoff, int Stalls)
{
    public const int StalledCallsBeforeTakeover = 1_000;

    public static readonly PurgeWalk Initial = new(PurgeWindow.Start, DateTimeOffset.MinValue, 0);

    public bool Leads(DateTimeOffset cutoff) => cutoff >= LatestCutoff || Stalls >= StalledCallsBeforeTakeover;

    public PurgeWalk Next(DateTimeOffset cutoff, PurgeWindow? movingEnd, bool batchFilled)
    {
        if (Leads(cutoff))
        {
            return new PurgeWalk(batchFilled ? From : movingEnd ?? PurgeWindow.Start, cutoff, 0);
        }
        return batchFilled || movingEnd is null ? this with { Stalls = Stalls + 1 } : this with { From = movingEnd, Stalls = 0 };
    }
}
