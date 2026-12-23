using BackWave.Storage;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IJobOutputBatchStore
{
    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = JobOutputBatch.ValidatedDistinctIds(jobIds, Bounds);
        var outputs = new Dictionary<Guid, ReadOnlyMemory<byte>>(ids.Length);
        if (ids.Length == 0)
        {
            return outputs;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT job_id, output FROM backwave.jobs WHERE job_id = ANY(@ids) AND output IS NOT NULL", connection);
        command.Parameters.AddWithValue("ids", ids);

        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            outputs[reader.GetGuid(0)] = reader.GetFieldValue<byte[]>(1);
        }
        return outputs;
    }
}
