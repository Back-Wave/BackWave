namespace BackWave.Storage;

/// <summary>
/// The named size and batch limits a store enforces. With one exception (failure detail), these are
/// enforced with clear errors rather than silent truncation.
/// </summary>
public sealed record StoreBounds
{
    /// <summary>The largest serialized job payload accepted, in bytes. An over-limit enqueue is rejected.</summary>
    public int MaxPayloadBytes { get; init; } = 65_536;

    /// <summary>The longest accepted payload-type wire name, in characters. An over-limit enqueue is rejected.</summary>
    public int MaxWireNameLength { get; init; } = 128;

    /// <summary>
    /// The longest accepted tag key, in characters. Enforced on every tag write (enqueue, workflow
    /// enqueue, and the outcome-reported tag delta): an over-limit tag is rejected, never truncated,
    /// so no adapter can silently clip a key to fit its column. The SQL Server and Oracle adapters
    /// store tags in fixed-width columns (200 and 256 characters), so they reject a wider bound when
    /// the store is created: on those adapters this bound can only be tightened.
    /// </summary>
    public int MaxTagKeyLength { get; init; } = 200;

    /// <summary>
    /// The longest accepted tag value (or label text), in characters. Enforced on every tag write the
    /// same way as <see cref="MaxTagKeyLength"/>: an over-limit tag is rejected, never truncated, and
    /// the SQL Server and Oracle adapters cap it at their column width.
    /// </summary>
    public int MaxTagValueLength { get; init; } = 200;

    /// <summary>
    /// The most jobs a single claim call may return. A larger request is clamped down to this. This is a
    /// safety ceiling that keeps one claim statement and its result set bounded. It does not set throughput:
    /// each Worker Group sets its own claim size with its <c>MaxClaimBatch</c> option, and several groups can
    /// share one store. A group whose claim size is above this ceiling gets a warning when it starts. The Oracle
    /// adapter leases a claim with one IN list, so it rejects a value above 1,000 when the store is created.
    /// Defaults to 256.
    /// </summary>
    public int MaxClaimBatch { get; init; } = 256;

    /// <summary>The most parents a single job may declare. An enqueue exceeding it is rejected.</summary>
    public int MaxParentsPerJob { get; init; } = 16;

    /// <summary>
    /// The largest page a monitor read returns. A listing that asks for a larger page is clamped down to this. A batch
    /// read refuses a larger request instead: <see cref="IJobHistoryBatchStore.GetJobHistoriesAsync"/> and
    /// <see cref="IJobOutputBatchStore.GetJobOutputsAsync"/> each throw an <see cref="ArgumentException"/> when asked
    /// for more job ids than this, and read nothing.
    /// </summary>
    public int MaxMonitorPageSize { get; init; } = 200;

    /// <summary>
    /// The batch of each retention purge: the most jobs one <see cref="IJobStore.PurgeTerminalAsync"/> call removes, the
    /// most reservations one <see cref="IBudgetStore.ReclaimAsync"/> call reclaims, and the most records
    /// one <see cref="IGovernanceAuditStore.PurgeGovernanceRecordsAsync"/> call deletes. A larger request is clamped down
    /// to this, and later calls take the rest. Defaults to 500.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job purge call on the SQL stores reads at most this many jobs past the cutoff for each terminal state in each of
    /// two windows: the jobs that ended last before the cutoff, and a window that moves on from call to call and starts
    /// over after the last one. It also reads every member of each workflow that has a job in those windows. So the
    /// call's cost does not grow with the number of jobs in the store, only with this value and the size of those
    /// workflows. A due job that neither window holds goes once the moving window reaches it. Each call that deletes
    /// fewer jobs than it may moves that window on by one batch, so the job goes within the number of jobs past the
    /// cutoff divided by the batch the store uses, plus two, such calls of its class, if no more jobs pass the cutoff
    /// meanwhile. Only a call that moves the window counts: when calls from several nodes read the window at once, one
    /// of them moves it. A due job that another call held locked while the window passed it waits for the next pass. The
    /// store keeps the window's position in the database, one row for each class, so a restart or a deploy goes on from
    /// where the last call left it, and calls from every node move the same window. A call reads that row with one key
    /// lookup, and writes it when the window changes.
    /// </para>
    /// <para>
    /// With worker groups that keep a class for different periods, a call moves the window only up to its own cutoff,
    /// and only a call with the latest cutoff starts it over, so the bound counts the calls of the group with the
    /// shortest period. If 1,000 calls in a row with other cutoffs cannot move the window, the next call takes the lead
    /// with its own cutoff. So when the group with the shortest period stops sweeping, the others go on after 1,000 such
    /// calls. A group whose sweeps come more than 1,000 such calls apart, for example a long maintenance interval
    /// against many nodes of another group, keeps losing the lead, and a job only it finds waits until the other
    /// groups' cutoff passes it. While a class has more due jobs than one batch on each call, the calls fill their batch
    /// and the window does not move.
    /// </para>
    /// <para>
    /// The call's cleanup deletes at most this many emptied workflow rows, and a tenth more (at least one) for rows
    /// that earlier calls left empty.
    /// </para>
    /// <para>
    /// The SQL Server store uses at most 1,000 and the Oracle store at most 500 for the job purge and its cleanup,
    /// whatever this value. The reclaim and the governance purge take this value as it is on every store.
    /// </para>
    /// </remarks>
    public int MaxPurgeBatch { get; init; } = 500;

    /// <summary>
    /// How many recently skipped ticks a recurring schedule retains (from no-overlap or catch-up),
    /// newest last. Older skips age out so the column cannot grow without limit.
    /// </summary>
    public int MaxRecordedSkippedTicks { get; init; } = 32;

    /// <summary>
    /// How many transition-log entries a single job retains over its life, newest kept. When a state
    /// change would exceed this cap, the oldest transition is dropped — keeping the history bounded
    /// for a job that churns through many retries. Must be 1 or more: a job always keeps the transition
    /// it just recorded.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1. To record no history, set the
    /// store options' <c>HistoryPolicy</c> to <see cref="JobHistoryPolicy.Off"/>.</exception>
    public int MaxTransitionsPerJob
    {
        get;
        init
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxTransitionsPerJob), value,
                    "MaxTransitionsPerJob must be 1 or more. To record no transition history, set the store "
                    + "options' HistoryPolicy to JobHistoryPolicy.Off.");
            }
            field = value;
        }
    } = 64;

    /// <summary>
    /// The cap on a stored failure-detail string (the exception type, message, and stack captured on a
    /// failing attempt), in bytes. Unlike the other bounds, this one truncates rather than rejects:
    /// failure detail is write-only diagnostics, never a semantic input, so a clipped stack is
    /// preferable to a refused outcome.
    /// </summary>
    public int MaxFailureDetailBytes { get; init; } = 8_192;

    /// <summary>
    /// The cap on a stored job-output blob, in bytes. Unlike <see cref="MaxFailureDetailBytes"/>, this
    /// one rejects rather than truncates: output is functional data a descendant deserializes, and a
    /// clipped serialized blob cannot be deserialized, so over-limit output fails the outcome write
    /// loudly instead of silently corrupting the reader. Defaults to the payload cap, the natural size
    /// class for one job's result.
    /// </summary>
    public int MaxOutputBytes { get; init; } = 65_536;

    /// <summary>
    /// The largest state blob a store with <see cref="IStateBlobStore"/> accepts, in bytes. Like
    /// <see cref="MaxOutputBytes"/>, this one rejects rather than truncates: a clipped state cannot be
    /// read back. Defaults to 16 MiB.
    /// </summary>
    public int MaxStateBlobBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>
    /// The largest signal payload a store with <see cref="ISignalInboxStore"/> accepts, in bytes. An
    /// over-limit post is rejected, never truncated. Defaults to 64 KiB.
    /// </summary>
    public int MaxSignalPayloadBytes { get; init; } = 65_536;

    /// <summary>
    /// The most unconsumed signals that have not expired one run may hold in a store with
    /// <see cref="ISignalInboxStore"/>. A post past it returns <see cref="SignalPostResult.InboxFull"/>.
    /// Defaults to 256.
    /// </summary>
    public int MaxPendingSignalsPerRun { get; init; } = 256;

    /// <summary>
    /// The largest governance record detail a store with <see cref="IGovernanceAuditStore"/> accepts, in bytes.
    /// An over-limit write is rejected, never truncated. Defaults to 64 KiB.
    /// </summary>
    public int MaxGovernanceDetailBytes { get; init; } = 65_536;

    /// <summary>
    /// The longest text field of a governance record a store with <see cref="IGovernanceAuditStore"/> accepts, in
    /// characters: the actor, the subject, the agent, the deployment, the capability, the effect, the resource,
    /// the approver, the outcome, the reason code, and the action hash. An over-limit write is rejected,
    /// never truncated. Defaults to 256.
    /// </summary>
    public int MaxGovernanceTextLength { get; init; } = 256;

    /// <summary>
    /// Clamps a failure-detail string to <see cref="MaxFailureDetailBytes"/> UTF-8 bytes, truncating
    /// (never rejecting) so every store bounds it identically. Null and already-short detail pass
    /// through untouched. Truncation is byte-exact and never splits a UTF-8 code point, so the result
    /// always round-trips as valid text.
    /// </summary>
    /// <param name="detail">The failure detail to clamp, or null.</param>
    /// <returns>The original string when null or within the cap; otherwise a truncated copy that ends on a complete code point.</returns>
    public string? ClampFailureDetail(string? detail)
    {
        if (detail is null)
        {
            return null;
        }
        var bytes = System.Text.Encoding.UTF8.GetByteCount(detail);
        if (bytes <= MaxFailureDetailBytes)
        {
            return detail;
        }
        var buffer = System.Text.Encoding.UTF8.GetBytes(detail);
        var length = MaxFailureDetailBytes;
        // Back up off a continuation byte (10xxxxxx) so we never cut mid-code-point.
        while (length > 0 && (buffer[length] & 0b1100_0000) == 0b1000_0000)
        {
            length--;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>
    /// Finds the first tag in <paramref name="tags"/> whose key exceeds <see cref="MaxTagKeyLength"/> or
    /// whose value exceeds <see cref="MaxTagValueLength"/>, so every store rejects the same tag on the
    /// same threshold. Null (or an empty set) has nothing to reject.
    /// </summary>
    /// <param name="tags">The tag set about to be written, or null.</param>
    /// <returns>The first over-limit tag, or null when every tag is within both bounds.</returns>
    public JobTag? FindOverLengthTag(JobTags? tags)
    {
        if (tags is null)
        {
            return null;
        }
        foreach (var tag in tags)
        {
            if (tag.Key.Length > MaxTagKeyLength || tag.Value.Length > MaxTagValueLength)
            {
                return tag;
            }
        }
        return null;
    }

    /// <summary>The default bounds, used when a store is configured without explicit ones.</summary>
    public static StoreBounds Default { get; } = new();
}
