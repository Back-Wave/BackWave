using System.Data;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IJobHistoryBatchStore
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

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // More ids than one IN list holds are read by several statements, which a serializable transaction keeps
        // one consistent read.
        await using var transaction = ids.Length > MaxInListIds
            ? (OracleTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false)
            : null;
        foreach (var slice in ids.Chunk(MaxInListIds))
        {
            // Driven from jobs so an existing job with no transition still yields one row, with a null ordinal.
            await using var command = Cmd(
                $"""
                SELECT j.job_id, t.ordinal, t.recorded_at, t.state, t.attempt, t.failure_detail
                FROM backwave.jobs j
                LEFT JOIN backwave.job_transitions t ON t.job_id = j.job_id
                WHERE j.job_id IN ({ParameterList("j", slice.Length)})
                ORDER BY j.job_id, t.ordinal
                """,
                connection, transaction);
            AddIdList(command, "j", slice);

            List<JobTransition>? rows = null;
            await using var reader = await ExecuteLobReaderAsync(command, Bounds.MaxFailureDetailBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var jobId = ReadGuid(reader, 0);
                if (!histories.ContainsKey(jobId))
                {
                    histories[jobId] = rows = [];
                }
                if (!reader.IsDBNull(1))
                {
                    rows!.Add(new JobTransition(
                        reader.GetInt64(1),
                        ReadTstz(reader, 2),
                        ReadState(reader, 3),
                        reader.GetInt32(4),
                        ReadTextOrNull(reader, 5)));
                }
            }
        }
        return histories;
    }
}
