using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore
{
    // GLOB compares case-sensitively, so only the canonical lowercase text of a run id matches.
    private static readonly string CanonicalRunId = string.Join("-", new[] { 8, 4, 4, 4, 12 }.Select(n => string.Concat(Enumerable.Repeat("[0-9a-f]", n))));

    private const string RunIsGone =
        $"NOT EXISTS (SELECT 1 FROM backwave_agent_run_attributes a WHERE a.key = '{RunAttribute.RunKey}' AND a.value = r.run_id)";

    private static readonly string RunWithoutARow =
        $"""
        FROM backwave_agent_run_attributes a
        JOIN backwave_workflows w ON w.workflow_id = a.workflow_id
        WHERE a.key = '{RunAttribute.RunKey}' AND a.value GLOB '{CanonicalRunId}' AND w.name <> ''
          AND NOT EXISTS (SELECT 1 FROM backwave_agent_runs s WHERE s.run_id = a.value)
        """;

    private const string RunChangedSinceItsRefresh =
        """
        s.ended_at IS NULL AND s.dirty_version = s.clean_version
        AND EXISTS (
            SELECT 1 FROM backwave_jobs j
            WHERE j.workflow_id = s.segment_id AND j.terminal_at > s.refreshed_at AND j.terminal_at < $endedBefore)
        """;

    /// <inheritdoc/>
    public async ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        // Each scan reads every row of its table, which takes seconds on a database of many runs, so the scans run
        // outside the write lock and the writes test each id they found again under it.
        IReadOnlyList<Guid> gone, missing, changed;
        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            gone = await ReadRunIdsAsync(connection, $"SELECT r.run_id FROM backwave_agent_runs r WHERE {RunIsGone} LIMIT $limit", limit, cancellationToken)
                .ConfigureAwait(false);
            missing = await ReadRunIdsAsync(connection, $"SELECT DISTINCT a.value {RunWithoutARow} LIMIT $limit", limit, cancellationToken)
                .ConfigureAwait(false);
            await using var find = Cmd($"SELECT s.run_id FROM backwave_agent_runs s WHERE {RunChangedSinceItsRefresh} LIMIT $limit", connection);
            find.Parameters.AddWithValue("$limit", limit);
            find.Parameters.AddWithValue("$endedBefore", SqliteValueCodec.ToTicks(endedBefore));
            changed = await ReadAllAsync(find, reader => SqliteValueCodec.ToGuid(reader.GetString(0)), cancellationToken).ConfigureAwait(false);
        }
        if (gone.Count == 0 && missing.Count == 0 && changed.Count == 0)
        {
            return new RunSummaryReconcileResult(0, 0, 0);
        }
        return await InWriteTransactionAsync(
            transaction: null,
            async (connection, transaction, _) =>
            {
                await using var delete = Cmd(
                    $"DELETE FROM backwave_agent_runs AS r WHERE r.run_id IN (SELECT value FROM json_each($ids)) AND {RunIsGone}",
                    connection, transaction);
                delete.Parameters.AddWithValue("$ids", JsonIds(gone));
                var deleted = await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                await using var add = Cmd(
                    $"""
                    INSERT INTO backwave_agent_runs (
                        run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version, refreshed_at)
                    SELECT run_id, workflow_id, name, 0, 0, 0, 0, created_at, 1, 0, 0
                    FROM (
                        SELECT a.value AS run_id, w.workflow_id, w.name, w.created_at,
                               ROW_NUMBER() OVER (PARTITION BY a.value ORDER BY w.created_at DESC, w.workflow_id DESC) AS newest
                        {RunWithoutARow}
                          AND a.value IN (SELECT value FROM json_each($ids)))
                    WHERE newest = 1
                    ON CONFLICT (run_id) DO NOTHING
                    """,
                    connection, transaction);
                add.Parameters.AddWithValue("$ids", JsonIds(missing));
                var added = await add.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                await using var mark = Cmd(
                    $"""
                    UPDATE backwave_agent_runs AS s SET dirty_version = s.dirty_version + 1
                    WHERE s.run_id IN (SELECT value FROM json_each($ids)) AND {RunChangedSinceItsRefresh}
                    """,
                    connection, transaction);
                mark.Parameters.AddWithValue("$ids", JsonIds(changed));
                mark.Parameters.AddWithValue("$endedBefore", SqliteValueCodec.ToTicks(endedBefore));
                var marked = await mark.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                return (new RunSummaryReconcileResult(deleted, added, marked), deleted + added + marked > 0);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<Guid>> ReadRunIdsAsync(SqliteConnection connection, string sql, int limit, CancellationToken cancellationToken)
    {
        await using var command = Cmd(sql, connection);
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadAllAsync(command, reader => SqliteValueCodec.ToGuid(reader.GetString(0)), cancellationToken).ConfigureAwait(false);
    }
}
