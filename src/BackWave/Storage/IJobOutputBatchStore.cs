namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IJobOutputBatchStore</c>, like
/// <see cref="IJobHistoryBatchStore"/>) that reads the output blobs of up to one monitor page of jobs in one call,
/// instead of one <see cref="IJobStore.GetJobOutputAsync"/> call per job.
/// </summary>
public interface IJobOutputBatchStore
{
    /// <summary>
    /// Reads the output blob of each job in <paramref name="jobIds"/>. An id is a key of the result exactly when
    /// <see cref="IJobStore.GetJobOutputAsync"/> returns a blob for it, and its value holds the same bytes, an empty
    /// blob included where the store keeps one. So an id is not a key when its job never set output, did not end in a
    /// Success outcome, does not exist, or was purged. Each key appears once, even when <paramref name="jobIds"/>
    /// repeats it. The jobs are not read from one snapshot: each blob is consistent on its own, as a single
    /// <see cref="IJobStore.GetJobOutputAsync"/> call is.
    /// </summary>
    /// <param name="jobIds">
    /// The jobs to read, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids, repeats included. Empty reads
    /// nothing and returns an empty result.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The output blob of each job that has one, keyed by its id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="jobIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is read.
    /// </exception>
    ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default);
}

internal static class JobOutputBatch
{
    internal static Guid[] ValidatedDistinctIds(IReadOnlyCollection<Guid> jobIds, StoreBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count > bounds.MaxMonitorPageSize)
        {
            throw new ArgumentException(
                $"A job output batch reads at most {bounds.MaxMonitorPageSize} job ids; got {jobIds.Count}.", nameof(jobIds));
        }
        return [.. jobIds.Distinct()];
    }
}
