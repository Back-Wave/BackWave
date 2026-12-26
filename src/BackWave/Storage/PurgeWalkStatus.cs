namespace BackWave.Storage;

/// <summary>
/// Where the retention purge walk of one terminal state class stands, as the store last recorded it. Retention
/// purges a class in bounded calls. Besides the newest jobs past the cutoff, each call reads one window of a walk
/// that moves on from call to call, oldest first, and wraps back to the start when it reaches the end of the
/// class. Every node moves the same walk, and it survives restarts. A due job that only the walk can reach, for
/// example a member of a workflow that ended long ago behind many jobs of runs that have not ended, goes when
/// the walk passes it. So while the walk keeps wrapping, no due job stays more than one lap past its window.
/// <para>
/// The walk stops wrapping when every call fills its batch, or when more jobs that must stay pass the cutoff per
/// call than one batch holds, or when no purge call runs. A lap also grows with the number of jobs past the
/// cutoff that stay, such as the members of runs that never end. Read <see cref="SinceWrapAt"/> to see it, and
/// <see cref="IsBehindAt"/> for the verdict.
/// </para>
/// <para>
/// The time is measured in cutoffs, not on a clock: a wrap records the cutoff of the call that made it, and the
/// reader subtracts that from its own cutoff, now minus the retention. So a reader needs no clock of the store,
/// and the value grows when no purge call runs. A shorter retention makes the value jump up at once, which is
/// true: the jobs it makes due have not been walked.
/// </para>
/// </summary>
public sealed record PurgeWalkStatus
{
    private static readonly TimeSpan MinimumBehindThreshold = TimeSpan.FromMinutes(1);

    /// <summary>The terminal state class this walk purges.</summary>
    public required TerminalStateClass StateClass { get; init; }

    /// <summary>
    /// The cutoff of the purge call that started the current lap: the last call that wrapped the walk, or the
    /// first call that led a walk that has not wrapped yet. <see langword="null"/> when the store has not recorded
    /// one.
    /// </summary>
    public DateTimeOffset? WrappedCutoff { get; init; }

    /// <summary>
    /// How far the current lap has come: the terminal instant of the last job the walk passed. The lap ends
    /// when it reaches the cutoff. <see langword="null"/> when the walk stands at the start of a lap.
    /// </summary>
    public DateTimeOffset? Position { get; init; }

    /// <summary>
    /// How long the walk has gone without a wrap, measured against a reader's retention for this class: the
    /// reader's cutoff (<paramref name="now"/> minus <paramref name="retention"/>) minus
    /// <see cref="WrappedCutoff"/>, and never less than zero. With one retention for the whole cluster this is
    /// the time since the last wrap. Several retentions share one walk, and the shortest leads it, so measure
    /// with the shortest retention you run for the class. The node whose purge call recorded
    /// <see cref="WrappedCutoff"/> took it from its own clock, so when that clock runs ahead of the reader's, the
    /// result reads lower than the true time since the wrap by the same amount, down to zero.
    /// </summary>
    /// <param name="now">The reader's current instant.</param>
    /// <param name="retention">How long the reader keeps jobs of this class, such as <c>RetentionPolicy.KeepSucceeded</c>.</param>
    /// <returns>The time since the last wrap, or <see langword="null"/> when <see cref="WrappedCutoff"/> is <see langword="null"/>.</returns>
    public TimeSpan? SinceWrapAt(DateTimeOffset now, TimeSpan retention)
    {
        if (WrappedCutoff is not { } wrapped)
        {
            return null;
        }
        var since = now - retention - wrapped;
        return since > TimeSpan.Zero ? since : TimeSpan.Zero;
    }

    /// <summary>
    /// True when the walk has gone longer without a wrap than <see cref="BehindThreshold"/> allows for
    /// <paramref name="retention"/>: a due job that only the walk can reach may then stay more than a tenth of
    /// its window past it. False while <see cref="WrappedCutoff"/> is <see langword="null"/>.
    /// </summary>
    /// <param name="now">The reader's current instant.</param>
    /// <param name="retention">How long the reader keeps jobs of this class.</param>
    /// <returns><see langword="true"/> when the walk is behind at <paramref name="now"/>.</returns>
    public bool IsBehindAt(DateTimeOffset now, TimeSpan retention) =>
        SinceWrapAt(now, retention) > BehindThreshold(retention);

    /// <summary>
    /// The longest time without a wrap that still counts as caught up: a tenth of <paramref name="retention"/>,
    /// and at least one minute, so that the few seconds between maintenance ticks never read as behind.
    /// </summary>
    /// <param name="retention">How long the reader keeps jobs of this class.</param>
    /// <returns>The threshold above which <see cref="IsBehindAt"/> is true.</returns>
    public static TimeSpan BehindThreshold(TimeSpan retention) =>
        TimeSpan.FromTicks(Math.Max(retention.Ticks / 10, MinimumBehindThreshold.Ticks));
}
