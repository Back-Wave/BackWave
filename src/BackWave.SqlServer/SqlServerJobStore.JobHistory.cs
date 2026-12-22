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
        var ids = JobHistoryBatch.DistinctIds(jobIds, Bounds);
        var histories = new Dictionary<Guid, IReadOnlyList<JobTransition>>(ids.Length);
        if (ids.Length == 0)
        {
            return histories;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The ids ride in as one JSON parameter, as the heartbeat does, with INNER LOOP JOIN pinning a seek per id.
        // Driven from jobs so an existing job with no transition still yields one row, with a null ordinal.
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

        List<JobTransition>? rows = null;
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var jobId = reader.GetGuid(0);
            if (!histories.ContainsKey(jobId))
            {
                histories[jobId] = rows = [];
            }
            if (!reader.IsDBNull(1))
            {
                rows!.Add(new JobTransition(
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
