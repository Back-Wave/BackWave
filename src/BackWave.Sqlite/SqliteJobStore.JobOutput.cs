using BackWave.Sqlite.Internal;
using BackWave.Storage;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IJobOutputBatchStore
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

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT job_id, output FROM backwave_jobs
            WHERE job_id IN (SELECT value FROM json_each($ids)) AND output IS NOT NULL
            """,
            connection);
        command.Parameters.AddWithValue("$ids", JsonIds(ids));

        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.GetValue(1) is byte[] bytes)
            {
                outputs[SqliteValueCodec.ToGuid(reader.GetString(0))] = bytes;
            }
        }
        return outputs;
    }
}
