using System.Data;
using System.Text.Json;
using BackWave.Storage;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IJobOutputBatchStore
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

        // OPENJSON gives the optimizer no row count, so INNER LOOP JOIN pins one primary-key seek per id.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT j.job_id, j.output
            FROM OPENJSON(@ids) WITH (job_id uniqueidentifier '$') d
            INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
            WHERE j.output IS NOT NULL
            """,
            connection);
        command.Parameters.Add("ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ids);

        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            outputs[reader.GetGuid(0)] = reader.GetFieldValue<byte[]>(1);
        }
        return outputs;
    }
}
