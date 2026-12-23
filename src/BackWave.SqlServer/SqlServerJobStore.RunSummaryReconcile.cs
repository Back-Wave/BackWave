using System.Data;
using BackWave.Storage;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore
{
    /// <inheritdoc/>
    public async ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var delete = Cmd(
            $"""
             DELETE TOP (@limit) u FROM backwave.agent_runs u
             WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a {RunIndexRowsNow} WHERE a.run_id = u.run_id)
             """,
            connection);
        delete.Parameters.Add("limit", SqlDbType.Int).Value = limit;
        var deleted = await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        // A run start or another reconcile that inserts a row after the NOT EXISTS read fails the insert with 2627, which
        // rolls back only the insert. A name longer than the agent column (DATALENGTH counts two bytes a character)
        // would fail the insert of every row, so only a workflow whose name fits counts.
        await using var add = Cmd(
            $"""
            DECLARE @bw_try int = 1, @bw_added int = 0;
            WHILE 1 = 1
            BEGIN
                BEGIN TRY
                    INSERT INTO backwave.agent_runs (
                        run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version, refreshed_at)
                    SELECT TOP (@limit) m.run_id, m.workflow_id, m.name, 0, 0, 0, 0, m.started_at, 1, 0, 0
                    FROM (
                        SELECT a.run_id, w.workflow_id, w.name, {UtcTicks("w.created_at")} AS started_at,
                               ROW_NUMBER() OVER (PARTITION BY a.run_id ORDER BY w.created_at DESC, w.workflow_id DESC) AS newest
                        FROM backwave.agent_run_attributes a
                        JOIN backwave.workflows w ON w.workflow_id = a.workflow_id
                        WHERE a.run_id IS NOT NULL AND DATALENGTH(w.name) BETWEEN 1 AND {GovernanceTextColumnLength * 2}
                          AND NOT EXISTS (SELECT 1 FROM backwave.agent_runs s WHERE s.run_id = a.run_id)) m
                    WHERE m.newest = 1;
                    SET @bw_added = @@ROWCOUNT;
                    BREAK;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                END CATCH;
                IF @bw_try = {InsertOrLockTries} BREAK;
                SET @bw_try += 1;
            END;
            SELECT @bw_added;
            """,
            connection);
        add.Parameters.Add("limit", SqlDbType.Int).Value = limit;
        var added = (int)(await add.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        await using var find = Cmd(
            $"""
            SELECT TOP (@limit) s.run_id FROM backwave.agent_runs s
            WHERE s.ended_at IS NULL AND s.dirty_version = s.clean_version
              AND EXISTS (
                  SELECT 1 FROM backwave.jobs j
                  WHERE j.workflow_id = s.segment_id AND {UtcTicks("j.terminal_at")} > s.refreshed_at AND j.terminal_at < @endedBefore)
            """,
            connection);
        find.Parameters.Add("limit", SqlDbType.Int).Value = limit;
        find.Parameters.Add("endedBefore", SqlDbType.DateTimeOffset).Value = endedBefore;
        var changed = new List<Guid>();
        await using (var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                changed.Add(reader.GetGuid(0));
            }
        }
        foreach (var chunk in changed.Chunk(options.Bounds.MaxMonitorPageSize))
        {
            await MarkRunsDirtyAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        return new RunSummaryReconcileResult(deleted, added, changed.Count);
    }

    // UTC ticks of a datetimeoffset column: microseconds since 1970 by DATEDIFF_BIG, which does not overflow, and the
    // tick digit from the nanoseconds.
    private static string UtcTicks(string column)
        => $"DATEDIFF_BIG(microsecond, CAST('1970-01-01' AS datetime2(7)), CAST(SWITCHOFFSET({column}, '+00:00') AS datetime2(7))) * 10"
            + $" + DATEPART(nanosecond, {column}) / 100 % 10 + 621355968000000000";
}
