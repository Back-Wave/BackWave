using BackWave.Storage;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IJobHistoryBatchStore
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

        // Driven from jobs so an existing job with no transition still yields one row, with a null ordinal.
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT j.job_id, t.ordinal, t.recorded_at, t.state, t.attempt, t.failure_detail
            FROM backwave.jobs j
            LEFT JOIN backwave.job_transitions t ON t.job_id = j.job_id
            WHERE j.job_id = ANY(@ids)
            ORDER BY j.job_id, t.ordinal
            """,
            connection);
        command.Parameters.AddWithValue("ids", ids);

        List<JobTransition>? rows = null;
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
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
