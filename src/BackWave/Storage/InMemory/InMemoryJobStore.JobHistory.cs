namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IJobHistoryBatchStore
{
    /// <inheritdoc/>
    public ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> GetJobHistoriesAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = JobHistoryBatch.ValidatedDistinctIds(jobIds, _bounds);
        var histories = new Dictionary<Guid, IReadOnlyList<JobTransition>>(ids.Length);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (_jobs.ContainsKey(id))
                {
                    histories[id] = _transitions.TryGetValue(id, out var history) ? [.. history] : [];
                }
            }
        }
        return ValueTask.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>>(histories);
    }
}
