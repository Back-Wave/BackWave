using BackWave.Core;

namespace BackWave.Storage;

/// <summary>
/// What becomes of a job whose Lease ends without a success: the lease lapses, the worker hands it
/// back on a clean stop, or the attempt fails. Each path either retries the job or ends it. A pending
/// cancel wins on all three, so a job an operator cancelled never runs again.
/// </summary>
internal abstract record LeaseEnd
{
    private LeaseEnd()
    {
    }

    /// <summary>The job goes back to Scheduled, due at <paramref name="DueTime"/>.</summary>
    public sealed record Retry(DateTimeOffset DueTime) : LeaseEnd;

    /// <summary>The job ends in the terminal <paramref name="State"/> with <paramref name="Cause"/>.</summary>
    public sealed record End(JobState State, string Cause) : LeaseEnd;

    /// <summary>
    /// A lapsed lease. The claim already counted the Attempt, so it retries at the backoff instant or
    /// dead-letters at the ceiling.
    /// </summary>
    public static LeaseEnd Expire(int attempt, bool cancelRequested, DateTimeOffset now, RetryDisposition disposition)
        => cancelRequested
            ? Cancelled("Lease expired", attempt)
            : disposition.NextAttemptAt(attempt, now) is { } dueTime
                ? new Retry(dueTime)
                : new End(JobState.DeadLettered, $"Lease expired on attempt {attempt} (attempt ceiling reached).");

    /// <summary>
    /// A lease handed back on a clean stop. A clean stop is not a failure, so the job is due at
    /// <paramref name="now"/> with no backoff, but the ceiling still holds.
    /// </summary>
    public static LeaseEnd Relinquish(int attempt, bool cancelRequested, DateTimeOffset now, RetryDisposition disposition)
        => cancelRequested
            ? Cancelled("Lease relinquished", attempt)
            : disposition.NextAttemptAt(attempt, now) is null
                ? new End(JobState.DeadLettered, $"Lease relinquished on attempt {attempt} (attempt ceiling reached).")
                : new Retry(now);

    /// <summary>
    /// A failed attempt. Without a cancel pending, the Core's verdict in <paramref name="failure"/>
    /// stands: a retry instant, or a dead-letter with its error.
    /// </summary>
    public static LeaseEnd Fail(int attempt, bool cancelRequested, JobOutcome.Failure failure)
        => cancelRequested
            ? FailedWithACancel(attempt)
            : failure.NextDueTime is { } dueTime
                ? new Retry(dueTime)
                : new End(JobState.DeadLettered, failure.Error);

    /// <summary>
    /// The end of a failed attempt whose job has a cancel pending. A store that reads the flag inside
    /// its outcome write takes this as data and applies it to the rows that have the flag set.
    /// </summary>
    public static End FailedWithACancel(int attempt) => Cancelled("Handler failed", attempt);

    /// <summary>
    /// What a store answers for an outcome it applied, from the state it wrote: a failure that ended
    /// Cancelled met a pending cancel, and every other applied outcome is Applied.
    /// </summary>
    public static OutcomeResult Answer(JobOutcome reported, JobState written)
        => reported is JobOutcome.Failure && written == JobState.Cancelled
            ? OutcomeResult.Cancelled
            : OutcomeResult.Applied;

    /// <summary>
    /// The outcome as the store applied it, so the caller's logs and telemetry report the cancel a
    /// pending request made of a failure, not the retry or Dead-Letter the failure asked for.
    /// </summary>
    public static JobOutcome Applied(JobOutcome reported, int attempt, OutcomeResult result)
        => result is OutcomeResult.Cancelled ? new JobOutcome.Cancelled(FailedWithACancel(attempt).Cause) : reported;

    private static End Cancelled(string how, int attempt)
        => new(JobState.Cancelled, $"{how} on attempt {attempt} (cancel requested).");
}
