using System.Data;
using System.Text.Json;
using BackWave.Storage;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IJobHistoryBatchStore
{
    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> GetJobHistoriesAsync(
        IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = JobHistoryBatch.ValidatedDistinctIds(jobIds, Bounds);
        var histories = new Dictionary<Guid, IReadOnlyList<JobTransition>>(ids.Length);
        if (ids.Length == 0)
        {
            return histories;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // OPENJSON gives the optimizer no row count, so INNER LOOP JOIN pins one primary-key seek per id.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT j.job_id, t.ordinal, t.recorded_at, t.state, t.attempt, t.failure_detail
            FROM OPENJSON(@ids) WITH (job_id uniqueidentifier '$') d
            INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
            LEFT JOIN backwave.job_transitions t ON t.job_id = j.job_id
            ORDER BY j.job_id, t.ordinal
            """,
            connection);
        command.Parameters.Add("ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ids);

        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var jobId = reader.GetGuid(0);
            if (!histories.TryGetValue(jobId, out var history))
            {
                histories[jobId] = history = new List<JobTransition>();
            }
            if (!reader.IsDBNull(1))
            {
                ((List<JobTransition>)history).Add(new JobTransition(
                    reader.GetInt64(1),
                    reader.GetFieldValue<DateTimeOffset>(2),
                    ReadState(reader, 3),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }
        return histories;
    }
}
