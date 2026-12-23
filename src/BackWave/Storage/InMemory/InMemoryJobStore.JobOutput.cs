namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IJobOutputBatchStore
{
    /// <inheritdoc/>
    public ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = JobOutputBatch.ValidatedDistinctIds(jobIds, _bounds);
        var outputs = new Dictionary<Guid, ReadOnlyMemory<byte>>(ids.Length);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (_jobs.TryGetValue(id, out var job) && job.Output is { } output)
                {
                    outputs[id] = output;
                }
            }
        }
        return ValueTask.FromResult<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>>(outputs);
    }
}
