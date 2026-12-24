using System.Data.Common;
using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore
{
    private static readonly string CanonicalLowercaseUuidGlob = string.Join(
        "-", new[] { 8, 4, 4, 4, 12 }.Select(length => string.Concat(Enumerable.Repeat("[0-9a-f]", length))));

    private const string CurrentSegment =
        """
        (WITH RECURSIVE chain (workflow_id, depth) AS (
            SELECT $workflowId, 0
            UNION ALL
            SELECT c.continued_in, chain.depth + 1
            FROM backwave_agent_run_continuations c
            JOIN chain ON c.workflow_id = chain.workflow_id
        )
        SELECT workflow_id FROM chain ORDER BY depth DESC LIMIT 1)
        """;

    // An id set as one JSON array parameter, which a statement reads with json_each. No statement binds one
    // parameter per id, so a set is never bounded by SQLite's limit on bound parameters.
    private static string JsonIds(IEnumerable<Guid> ids) => JsonSerializer.Serialize(ids.Select(SqliteValueCodec.ToText).ToArray());

    private static object IdOrNull(Guid? id) => id is { } value ? SqliteValueCodec.ToText(value) : DBNull.Value;

    private const string FirstPageCursor = "";

    private static string PageCursor(Guid? after) => after is { } id ? SqliteValueCodec.ToText(id) : FirstPageCursor;

    // SQLite turns an integer that overflows into a real, and its sum() throws on one, so a charge is added here
    // or in a CASE.
    private static long SaturatingAdd(long amount, long more) => amount > long.MaxValue - more ? long.MaxValue : amount + more;

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, _options.Bounds.MaxMonitorPageSize);
    }

    // A transaction that committed or rolled back has no connection, so it is refused.
    private (SqliteConnection Connection, SqliteTransaction Transaction) Enlist(DbTransaction transaction)
    {
        if (transaction is not SqliteTransaction { Connection: { } connection } sqliteTransaction)
        {
            throw new ArgumentException("The SQLite adapter enlists in SqliteTransaction instances only.", nameof(transaction));
        }
        _sameFileGuard.EnsureSameFile(connection);
        return (connection, sqliteTransaction);
    }

    // A statement that fails in SQLite leaves the transaction open with the writes made before it, so a throw
    // rolls back to the savepoint, and the caller's earlier writes stay as they were.
    private async ValueTask<T> InCallerSavepointAsync<T>(
        DbTransaction transaction, Func<SqliteConnection, SqliteTransaction, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        const string Savepoint = "agents_write";
        var (connection, callerTransaction) = Enlist(transaction);
        await callerTransaction.SaveAsync(Savepoint, cancellationToken).ConfigureAwait(false);
        (T Result, bool Wrote) written;
        try
        {
            written = await write(connection, callerTransaction).ConfigureAwait(false);
        }
        catch when (EngineEndedTheTransaction(connection))
        {
            throw;
        }
        catch
        {
            await RollBackToAsync(callerTransaction, Savepoint).ConfigureAwait(false);
            throw;
        }
        if (!written.Wrote)
        {
            await callerTransaction.RollbackAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
        }
        await callerTransaction.ReleaseAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
        return written.Result;
    }

    private static bool EngineEndedTheTransaction(SqliteConnection connection) => raw.sqlite3_get_autocommit(connection.Handle) != 0;

    // A ROLLBACK TO that fails leaves the transaction open with the writes made after the savepoint, so the whole
    // transaction is rolled back, as Postgres aborts one, and a commit cannot keep half a write.
    private static async ValueTask RollBackToAsync(SqliteTransaction transaction, string savepoint)
    {
        try
        {
            await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            await transaction.ReleaseAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async ValueTask<T> InWriteTransactionAsync<T>(
        DbTransaction? transaction,
        Func<SqliteConnection, SqliteTransaction, HashSet<string>, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var unpublishedHintQueues = new HashSet<string>(StringComparer.Ordinal);
            return await InCallerSavepointAsync(
                transaction,
                (callerConnection, callerTransaction) => write(callerConnection, callerTransaction, unpublishedHintQueues),
                cancellationToken).ConfigureAwait(false);
        }

        var hintQueues = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var (result, wrote) = await write(connection, ownTransaction, hintQueues).ConfigureAwait(false);
        if (!wrote)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _hintHub?.Publish(queue);
        }
        return result;
    }

    private static async ValueTask<IReadOnlyList<T>> ReadAllAsync<T>(
        SqliteCommand command, Func<SqliteDataReader, T> read, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }
        return rows;
    }

    // The key the prune's next window starts from.
    private string _pruneFrom = SqliteValueCodec.ToText(Guid.Empty);

    private (string Budgets, string Reservations) _ownersFrom = (SqliteValueCodec.ToText(Guid.Empty), SqliteValueCodec.ToText(Guid.Empty));

    private readonly PurgeWindows _purgeFrom = new();

    // A call reads a bounded set of rows whatever the size of the store. It checks the workflows its purge touched,
    // and a window of the next workflows rows in key order. The window finds a row that an earlier call left empty, as
    // a crash between the purge and this transaction does. The window takes what the touched workflows leave of
    // MaxPurgeBatch, but never less than a tenth of it, so it moves on while every purge is full, and it starts over at
    // the first key once it reads the last row. So a call deletes at most MaxPurgeBatch empty rows and a tenth more.
    private async Task PruneEmptyWorkflowsAsync(
        SqliteConnection connection, IReadOnlyCollection<Guid> touched, IReadOnlyCollection<Guid> purgedOutsideWorkflows,
        CancellationToken cancellationToken)
    {
        var max = _options.Bounds.MaxPurgeBatch;
        var windowSize = Math.Max(max - touched.Count, Math.Max(1, max / 10));
        var (orphaned, ownersNext) = await FindOrphanedBudgetOwnersAsync(connection, purgedOutsideWorkflows, windowSize, cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        List<Guid> keys;
        await using (var window = Cmd(
            "SELECT workflow_id FROM backwave_workflows WHERE workflow_id >= $from ORDER BY workflow_id LIMIT $size + 1",
            connection, transaction))
        {
            window.Parameters.AddWithValue("$from", _pruneFrom);
            window.Parameters.AddWithValue("$size", windowSize);
            keys = [];
            await using var reader = await window.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                keys.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
            }
        }
        var (windowKeys, next) = keys.Count > windowSize ? (keys[..windowSize], keys[windowSize]) : (keys, Guid.Empty);
        var empty = new List<Guid>();
        await using (var check = Cmd(
            """
            SELECT c.value FROM json_each($candidates) c
            JOIN backwave_workflows w ON w.workflow_id = c.value
            WHERE NOT EXISTS (SELECT 1 FROM backwave_jobs j WHERE j.workflow_id = c.value)
            """,
            connection, transaction))
        {
            check.Parameters.AddWithValue("$candidates", JsonIds(touched.Union(windowKeys)));
            await using var reader = await check.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                empty.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
            }
        }
        if (empty.Count + orphaned.Count > 0)
        {
            var segments = JsonIds([.. empty, .. orphaned]);
            await ChargeReservedBoundsAndPurgeSegmentBudgetsAsync(connection, transaction, segments, cancellationToken).ConfigureAwait(false);
            await using var prune = Cmd(
                $"""
                DELETE FROM backwave_agent_taken_keys
                WHERE run_id IN (
                        SELECT a.value FROM backwave_agent_run_attributes a
                        WHERE a.workflow_id IN (SELECT value FROM json_each($empty))
                          AND a.key = '{RunAttribute.RunKey}' AND a.value GLOB '{CanonicalLowercaseUuidGlob}'
                        UNION
                        SELECT s.run_id FROM backwave_agent_signals s
                        WHERE s.workflow_id IN (SELECT value FROM json_each($empty))
                        UNION
                        SELECT value FROM json_each($segmentsAsRunIds))
                  AND NOT EXISTS (SELECT 1 FROM backwave_workflows w
                                  WHERE w.workflow_id = backwave_agent_taken_keys.run_id
                                    AND w.workflow_id NOT IN (SELECT value FROM json_each($empty)))
                  AND NOT EXISTS (SELECT 1 FROM backwave_agent_run_attributes a
                                  WHERE a.key = '{RunAttribute.RunKey}' AND a.value = backwave_agent_taken_keys.run_id
                                    AND a.workflow_id NOT IN (SELECT value FROM json_each($empty)))
                  AND NOT EXISTS (SELECT 1 FROM backwave_agent_signals s
                                  WHERE s.run_id = backwave_agent_taken_keys.run_id
                                    AND s.workflow_id NOT IN (SELECT value FROM json_each($empty)));
                DELETE FROM backwave_agent_runs
                WHERE run_id IN (
                        SELECT a.value FROM backwave_agent_run_attributes a
                        WHERE a.workflow_id IN (SELECT value FROM json_each($empty))
                          AND a.key = '{RunAttribute.RunKey}' AND a.value GLOB '{CanonicalLowercaseUuidGlob}')
                  AND NOT EXISTS (SELECT 1 FROM backwave_agent_run_attributes a
                                  WHERE a.key = '{RunAttribute.RunKey}' AND a.value = backwave_agent_runs.run_id
                                    AND a.workflow_id NOT IN (SELECT value FROM json_each($empty)));
                DELETE FROM backwave_workflows WHERE workflow_id IN (SELECT value FROM json_each($empty))
                """,
                connection, transaction);
            prune.Parameters.AddWithValue("$empty", JsonIds(empty));
            prune.Parameters.AddWithValue("$segmentsAsRunIds", segments);
            await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await FailpointAsync("workflow-prune", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _pruneFrom = SqliteValueCodec.ToText(next);
        _ownersFrom = ownersNext;
    }

    private async Task<(List<Guid> Owners, (string Budgets, string Reservations) Next)> FindOrphanedBudgetOwnersAsync(
        SqliteConnection connection, IReadOnlyCollection<Guid> purgedOutsideWorkflows, int windowSize, CancellationToken cancellationToken)
    {
        var (budgets, nextBudget) = await ReadOwnerWindowAsync(
            "SELECT DISTINCT workflow_id FROM backwave_agent_budgets WHERE workflow_id >= $from ORDER BY workflow_id LIMIT $size + 1",
            connection, _ownersFrom.Budgets, windowSize, cancellationToken).ConfigureAwait(false);
        var (reservations, nextReservation) = await ReadOwnerWindowAsync(
            "SELECT DISTINCT workflow_id FROM backwave_agent_budget_reservations WHERE workflow_id >= $from ORDER BY workflow_id LIMIT $size + 1",
            connection, _ownersFrom.Reservations, windowSize, cancellationToken).ConfigureAwait(false);
        var orphaned = new List<Guid>();
        await using (var find = Cmd(
            """
            SELECT DISTINCT c.value FROM json_each($owners) c
            WHERE (EXISTS (SELECT 1 FROM backwave_agent_budgets b WHERE b.workflow_id = c.value)
                   OR EXISTS (SELECT 1 FROM backwave_agent_budget_reservations r
                              WHERE r.workflow_id = c.value AND r.reservation_state <> 0))
              AND NOT EXISTS (SELECT 1 FROM backwave_workflows w WHERE w.workflow_id = c.value)
              AND NOT EXISTS (SELECT 1 FROM backwave_jobs j WHERE j.job_id = c.value)
            """,
            connection))
        {
            find.Parameters.AddWithValue("$owners", JsonIds([.. purgedOutsideWorkflows, .. budgets, .. reservations]));
            await using var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                orphaned.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
            }
        }
        return (orphaned, (SqliteValueCodec.ToText(nextBudget), SqliteValueCodec.ToText(nextReservation)));
    }

    private async Task<(List<Guid> Owners, Guid Next)> ReadOwnerWindowAsync(
        string sql, SqliteConnection connection, string from, int size, CancellationToken cancellationToken)
    {
        var keys = new List<Guid>();
        await using var command = Cmd(sql, connection);
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$size", size);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
        }
        return keys.Count > size ? (keys[..size], keys[size]) : (keys, Guid.Empty);
    }

    private async Task ChargeReservedBoundsAndPurgeSegmentBudgetsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string segments, CancellationToken cancellationToken)
    {
        var charges = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var reserved = Cmd(
            """
            SELECT l.budget_key, r.bound
            FROM backwave_agent_budget_reservation_lines l
            JOIN backwave_agent_budget_reservations r ON r.reservation_id = l.reservation_id
            WHERE r.workflow_id IN (SELECT value FROM json_each($segments))
              AND r.reservation_state = 0 AND r.bound > 0
            """,
            connection, transaction))
        {
            reserved.Parameters.AddWithValue("$segments", segments);
            await using var reader = await reserved.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                charges[key] = SaturatingAdd(charges.GetValueOrDefault(key), reader.GetInt64(1));
            }
        }
        await using var purge = Cmd(
            """
            UPDATE backwave_agent_budgets
            SET consumed = CASE WHEN c.charge > 9223372036854775807 - consumed THEN 9223372036854775807
                                ELSE consumed + c.charge END
            FROM (SELECT json_extract(value, '$[0]') AS budget_key, json_extract(value, '$[1]') AS charge
                  FROM json_each($charges)) c
            WHERE backwave_agent_budgets.budget_key = c.budget_key;
            DELETE FROM backwave_agent_budgets WHERE workflow_id IN (SELECT value FROM json_each($segments));
            DELETE FROM backwave_agent_budget_reservation_lines
            WHERE reservation_id IN (SELECT reservation_id FROM backwave_agent_budget_reservations
                                     WHERE workflow_id IN (SELECT value FROM json_each($segments)));
            DELETE FROM backwave_agent_budget_reservations WHERE workflow_id IN (SELECT value FROM json_each($segments))
            """,
            connection, transaction);
        purge.Parameters.AddWithValue("$segments", segments);
        purge.Parameters.AddWithValue(
            "$charges", JsonSerializer.Serialize(charges.Select(charge => new object[] { charge.Key, charge.Value }).ToArray()));
        await purge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }
}
