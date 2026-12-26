using BackWave.Storage;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore
{
    /// <inheritdoc/>
    public async ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            """
            DELETE FROM backwave.agent_runs u
            WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = u.run_id) AND ROWNUM <= :take
            """,
            connection);
        delete.Parameters.Add(Int("take", limit));
        var deleted = await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        // NOT EXISTS leaves out every row this statement can see; IGNORE_ROW_ON_DUPKEY_INDEX skips a row that a run
        // start or another reconcile inserts after that read, instead of raising ORA-00001. The hint names the table
        // unqualified, as Oracle resolves it.
        await using var add = Cmd(
            $"""
            INSERT /*+ IGNORE_ROW_ON_DUPKEY_INDEX(agent_runs (run_id)) */
            INTO backwave.agent_runs (
                run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version, refreshed_at)
            SELECT run_id, workflow_id, agent, 0, 0, 0, 0, {Ticks("age")}, 1, 0, 0
            FROM (
                SELECT run_id, workflow_id, agent, age FROM (
                    SELECT a.run_id, w.workflow_id, DBMS_LOB.SUBSTR(w.name, {GovernanceTextColumnLength}, 1) AS agent,
                           SYS_EXTRACT_UTC(w.created_at) - TIMESTAMP '1970-01-01 00:00:00' AS age,
                           ROW_NUMBER() OVER (PARTITION BY a.run_id ORDER BY w.created_at DESC, w.workflow_id DESC) AS newest
                    FROM backwave.agent_run_attributes a
                    JOIN backwave.workflows w ON w.workflow_id = a.workflow_id
                    WHERE a.run_id IS NOT NULL AND DBMS_LOB.GETLENGTH(w.name) BETWEEN 1 AND {GovernanceTextColumnLength}
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_runs s WHERE s.run_id = a.run_id))
                WHERE newest = 1)
            WHERE ROWNUM <= :take
            """,
            connection);
        add.Parameters.Add(Int("take", limit));
        var added = await add.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await using var find = Cmd(
            $"""
            SELECT s.run_id FROM backwave.agent_runs s
            WHERE s.ended_at IS NULL AND s.dirty_version = s.clean_version
              AND EXISTS (
                  SELECT 1 FROM backwave.jobs j
                  WHERE j.workflow_id = s.segment_id AND j.terminal_at IS NOT NULL
                    AND {Ticks("(SYS_EXTRACT_UTC(j.terminal_at) - TIMESTAMP '1970-01-01 00:00:00')")} > s.refreshed_at
                    AND j.terminal_at < :endedBefore)
              AND ROWNUM <= :take
            """,
            connection);
        find.Parameters.Add(Int("take", limit));
        find.Parameters.Add(Tstz("endedBefore", endedBefore));
        var changed = new List<Guid>();
        await using (var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                changed.Add(ReadGuid(reader, 0));
            }
        }
        foreach (var chunk in changed.Chunk(options.Bounds.MaxMonitorPageSize))
        {
            await MarkRunsDirtyAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        return new RunSummaryReconcileResult(deleted, added, changed.Count);
    }

    // UTC ticks of an interval since 1970, counted from 1970 because Oracle reckons the dates before 1582 in the Julian
    // calendar.
    private static string Ticks(string sinceEpoch)
        => $"EXTRACT(DAY FROM {sinceEpoch}) * 864000000000 + EXTRACT(HOUR FROM {sinceEpoch}) * 36000000000"
            + $" + EXTRACT(MINUTE FROM {sinceEpoch}) * 600000000 + EXTRACT(SECOND FROM {sinceEpoch}) * 10000000 + 621355968000000000";
}
