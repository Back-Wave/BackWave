namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IJobHistoryBatchStore</c>, like
/// <see cref="IRunIndexStore"/>) that reads the transition logs of up to one monitor page of jobs in one
/// call, instead of one <see cref="IJobStore.GetJobHistoryAsync"/> call per job.
/// </summary>
public interface IJobHistoryBatchStore
{
    /// <summary>
    /// Reads the transition log of each job in <paramref name="jobIds"/>. Each id of an existing job is a key
    /// of the result once, even when <paramref name="jobIds"/> repeats it, and its value is the list
    /// <see cref="IJobStore.GetJobHistoryAsync"/> returns for that job: oldest first by ordinal, with the same
    /// fields. A job that exists but has no recorded transition, for example because the store records no
    /// history, maps to an empty list. An id of a job that does not exist, or that was purged, is not a key.
    /// The jobs are not read from one snapshot: each job's list is consistent on its own, as a single
    /// <see cref="IJobStore.GetJobHistoryAsync"/> call is.
    /// </summary>
    /// <param name="jobIds">
    /// The jobs to read, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids, repeats included. Empty
    /// reads nothing and returns an empty result.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Each existing job's transitions, oldest first, keyed by its id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="jobIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is read.
    /// </exception>
    ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> GetJobHistoriesAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default);
}

internal static class JobHistoryBatch
{
    // Every store validates and dedupes before it reads: a repeated id would otherwise double its rows on a join
    // or across IN-list chunks.
    internal static Guid[] DistinctIds(IReadOnlyCollection<Guid> jobIds, StoreBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count > bounds.MaxMonitorPageSize)
        {
            throw new ArgumentException(
                $"A job history batch reads at most {bounds.MaxMonitorPageSize} job ids; got {jobIds.Count}.", nameof(jobIds));
        }
        return [.. jobIds.Distinct()];
    }
}
