using BackWave.Storage;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore
{
    private const string CanonicalRunId = "'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'";

    /// <inheritdoc/>
    public async ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            $"""
            DELETE FROM backwave.agent_runs
            WHERE run_id IN (
                SELECT r.run_id FROM backwave.agent_runs r
                WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.key = '{RunAttribute.RunKey}' AND a.value = r.run_id::text)
                LIMIT @limit)
            """,
            connection);
        delete.Parameters.AddWithValue("limit", limit);
        var deleted = await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        // The CASE keeps the cast from a value that is not a run id, which the planner may test before the pattern.
        // A row that a run start or another reconcile inserts first stays, and the insert does not count it.
        await using var add = Cmd(
            $"""
            INSERT INTO backwave.agent_runs (
                run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version, refreshed_at)
            SELECT run_id, workflow_id, name, 0, 0, 0, 0, started_at, 1, 0, 0
            FROM (
                SELECT DISTINCT ON (a.value) a.value::uuid AS run_id, w.workflow_id, w.name,
                       (EXTRACT(EPOCH FROM w.created_at) * 10000000)::bigint + 621355968000000000 AS started_at
                FROM backwave.agent_run_attributes a
                JOIN backwave.workflows w ON w.workflow_id = a.workflow_id
                WHERE a.key = '{RunAttribute.RunKey}' AND a.value ~ {CanonicalRunId} AND w.name <> ''
                  AND NOT EXISTS (
                      SELECT 1 FROM backwave.agent_runs s
                      WHERE s.run_id = CASE WHEN a.value ~ {CanonicalRunId} THEN a.value::uuid END)
                ORDER BY a.value, w.created_at DESC, w.workflow_id DESC
                LIMIT @limit) AS missing
            ON CONFLICT (run_id) DO NOTHING
            """,
            connection);
        add.Parameters.AddWithValue("limit", limit);
        var added = await add.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await using var find = Cmd(
            """
            SELECT s.run_id FROM backwave.agent_runs s
            WHERE s.ended_at IS NULL AND s.dirty_version = s.clean_version
              AND EXISTS (
                  SELECT 1 FROM backwave.jobs j
                  WHERE j.workflow_id = s.segment_id
                    AND (EXTRACT(EPOCH FROM j.terminal_at) * 10000000)::bigint + 621355968000000000 > s.refreshed_at
                    AND j.terminal_at < @endedBefore)
            LIMIT @limit
            """,
            connection);
        find.Parameters.AddWithValue("limit", limit);
        find.Parameters.AddWithValue("endedBefore", endedBefore.ToUniversalTime());
        var changed = new List<Guid>();
        await using (var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                changed.Add(reader.GetGuid(0));
            }
        }
        foreach (var chunk in changed.Chunk(_options.Bounds.MaxMonitorPageSize))
        {
            await MarkRunsDirtyAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        return new RunSummaryReconcileResult(deleted, added, changed.Count);
    }
}
