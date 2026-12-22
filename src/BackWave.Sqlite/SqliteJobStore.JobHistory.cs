using BackWave.Sqlite.Internal;
using BackWave.Storage;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IJobHistoryBatchStore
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
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT j.job_id, t.ordinal, t.recorded_at, t.state, t.attempt, t.failure_detail
            FROM backwave_jobs j
            LEFT JOIN backwave_job_transitions t ON t.job_id = j.job_id
            WHERE j.job_id IN (SELECT value FROM json_each($ids))
            ORDER BY j.job_id, t.ordinal
            """,
            connection);
        command.Parameters.AddWithValue("$ids", JsonIds(ids));

        List<JobTransition>? rows = null;
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var jobId = SqliteValueCodec.ToGuid(reader.GetString(0));
            if (!histories.ContainsKey(jobId))
            {
                histories[jobId] = rows = [];
            }
            if (!reader.IsDBNull(1))
            {
                rows!.Add(new JobTransition(
                    reader.GetInt64(1),
                    SqliteValueCodec.FromTicks(reader.GetInt64(2)),
                    SqliteValueCodec.ToEnum<JobState>(reader.GetInt32(3)),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }
        return histories;
    }
}
