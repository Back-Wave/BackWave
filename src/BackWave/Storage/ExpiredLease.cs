using BackWave.Core;

namespace BackWave.Storage;

/// <summary>
/// What the expiry sweep does with one lapsed lease. The claim already counted the Attempt, so the
/// lapse either retries at the backoff instant or ends the job at the attempt ceiling. A pending
/// cancel wins over both: the worker is gone, so nobody is left to cancel cooperatively.
/// </summary>
internal abstract record ExpiredLease
{
    private ExpiredLease()
    {
    }

    /// <summary>The job goes back to Scheduled, due at <paramref name="DueTime"/>.</summary>
    public sealed record Retry(DateTimeOffset DueTime) : ExpiredLease;

    /// <summary>The job ends in the terminal <paramref name="State"/> with <paramref name="Cause"/>.</summary>
    public sealed record End(JobState State, string Cause) : ExpiredLease;

    public static ExpiredLease Decide(int attempt, bool cancelRequested, DateTimeOffset now, RetryDisposition disposition)
        => cancelRequested
            ? new End(JobState.Cancelled, $"Lease expired on attempt {attempt} (cancel requested).")
            : disposition.NextAttemptAt(attempt, now) is { } dueTime
                ? new Retry(dueTime)
                : new End(JobState.DeadLettered, $"Lease expired on attempt {attempt} (attempt ceiling reached).");
}
