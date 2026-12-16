using System.Data.Common;
using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IBudgetStore
{
    // sum() throws once a sum passes the largest integer, so the bounds are summed in two halves that cannot pass
    // it, and ReservedOf joins them, saturating.
    private const string BudgetRows =
        """
        SELECT b.budget_key, b.mode, b.unit, b.limit_value, b.consumed, b.workflow_id,
               COALESCE(sum(r.bound >> 32), 0), COALESCE(sum(r.bound & 4294967295), 0)
        FROM backwave_agent_budgets b
        LEFT JOIN backwave_agent_budget_reservation_lines l ON l.budget_key = b.budget_key AND l.reservation_state = 0
        LEFT JOIN backwave_agent_budget_reservations r ON r.reservation_id = l.reservation_id
        WHERE b.budget_key IN (SELECT value FROM json_each($keys))
        GROUP BY b.budget_key
        ORDER BY b.budget_key
        """;

    private enum ReservationState
    {
        Reserved,
        Settled,
        Released,
        Reclaimed,
    }

    private enum ReservationClose
    {
        Settle,
        Release,
        Reclaim,
    }

    /// <inheritdoc/>
    public async ValueTask<BudgetReserveResult> ReserveAsync(
        BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        reservation.Validate(nameof(reservation));
        if (reservation.Decision is { } decision)
        {
            RequireWritable(decision);
        }
        return await InWriteTransactionAsync(
            transaction,
            async (connection, ownOrCaller, _) =>
            {
                var result = await ReserveCoreAsync(connection, ownOrCaller, reservation, now, cancellationToken).ConfigureAwait(false);
                return (result, result is BudgetReserveResult.Reserved);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<BudgetReserveResult> ReserveCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, BudgetReservation reservation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var budgets = new Dictionary<string, BudgetRow>(StringComparer.Ordinal);
        bool exists, live;
        await using (var read = Cmd(
            $"""
            {BudgetRows};
            SELECT EXISTS (SELECT 1 FROM backwave_agent_budget_reservations WHERE reservation_id = $reservationId),
                   EXISTS (SELECT 1 FROM backwave_jobs
                           WHERE job_id = $jobId AND state = {(int)JobState.Leased} AND attempt = $attempt AND lease_expiry > $leaseNow)
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(reservation.Lines.Select(l => l.BudgetKey)));
            read.Parameters.AddWithValue("$reservationId", SqliteValueCodec.ToText(reservation.ReservationId));
            read.Parameters.AddWithValue("$jobId", SqliteValueCodec.ToText(reservation.JobId));
            read.Parameters.AddWithValue("$attempt", reservation.Attempt);
            read.Parameters.AddWithValue("$leaseNow", SqliteValueCodec.ToTicks(now));
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = ReadBudgetRow(reader);
                budgets.Add(row.BudgetKey, row);
            }
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            (exists, live) = (reader.GetBoolean(0), reader.GetBoolean(1));
        }
        GovernanceWriteResult? decided = live && !exists && reservation.Decision is { } decision
            ? await RecordDecisionCoreAsync(connection, transaction, decision, now, cancellationToken).ConfigureAwait(false)
            : null;

        var (result, drawn, created) = Reserving(reservation, live, exists, decided, budgets);
        if (result is not BudgetReserveResult.Reserved)
        {
            return result;
        }
        await using var insert = Cmd(
            """
            INSERT INTO backwave_agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
            SELECT json_extract(value, '$.key'), json_extract(value, '$.mode'), json_extract(value, '$.unit'),
                   json_extract(value, '$.limit'), 0, json_extract(value, '$.workflow')
            FROM json_each($created);
            INSERT INTO backwave_agent_budget_reservations (reservation_id, workflow_id, job_id, attempt, bound, reservation_state)
            VALUES ($reservationId, $workflowId, $jobId, $attempt, $bound, 0);
            INSERT INTO backwave_agent_budget_reservation_lines (reservation_id, budget_key, reservation_state)
            SELECT $reservationId, value, 0 FROM json_each($drawn)
            """,
            connection, transaction);
        insert.Parameters.AddWithValue("$created", JsonSerializer.Serialize(created.Select(b => new
        {
            key = b.BudgetKey,
            mode = (int)b.Mode,
            unit = b.Unit,
            limit = b.Limit,
            workflow = b.WorkflowId is { } workflowId ? SqliteValueCodec.ToText(workflowId) : null,
        })));
        insert.Parameters.AddWithValue("$reservationId", SqliteValueCodec.ToText(reservation.ReservationId));
        insert.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(reservation.WorkflowId));
        insert.Parameters.AddWithValue("$jobId", SqliteValueCodec.ToText(reservation.JobId));
        insert.Parameters.AddWithValue("$attempt", reservation.Attempt);
        insert.Parameters.AddWithValue("$bound", (object?)reservation.Bound ?? DBNull.Value);
        insert.Parameters.AddWithValue("$drawn", JsonSerializer.Serialize(drawn));
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static (BudgetReserveResult Result, string[] Drawn, NewBudget[] Created) Reserving(
        BudgetReservation reservation, bool live, bool exists, GovernanceWriteResult? decided, IReadOnlyDictionary<string, BudgetRow> budgets)
    {
        if (!live)
        {
            return (new BudgetReserveResult.AttemptNotLive(), [], []);
        }
        if (exists)
        {
            return (new BudgetReserveResult.AlreadyReserved(), [], []);
        }
        if (BudgetReserveResult.RefusalOf(decided) is { } refused)
        {
            return (refused, [], []);
        }
        var drawn = new List<string>();
        var created = new List<NewBudget>();
        foreach (var line in reservation.Lines.OrderBy(l => l.BudgetKey, StringComparer.Ordinal))
        {
            if (!budgets.TryGetValue(line.BudgetKey, out var budget))
            {
                var ownedByAnotherWorkflow = line.WorkflowId is { } owner && owner != reservation.WorkflowId;
                if (ownedByAnotherWorkflow)
                {
                    continue;
                }
                budget = new BudgetRow
                {
                    BudgetKey = line.BudgetKey,
                    Mode = line.Mode,
                    Unit = line.Unit,
                    Limit = line.Limit,
                    Consumed = 0,
                    Reserved = 0,
                    WorkflowId = line.WorkflowId,
                };
                created.Add(line);
            }
            if (budget.Unit != line.Unit)
            {
                throw new ArgumentException(
                    $"Budget {line.BudgetKey} counts {budget.Unit}, and the reservation draws {line.Unit}.", nameof(reservation));
            }
            if (budget.Denial(reservation.Bound) is { } denial)
            {
                return (new BudgetReserveResult.Denied(line.BudgetKey, denial), [], []);
            }
            drawn.Add(line.BudgetKey);
        }
        return (new BudgetReserveResult.Reserved(), [.. drawn], [.. created]);
    }

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> SettleAsync(
        Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (actual < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actual), actual, "An actual is 0 or more.");
        }
        return CloseAsync(reservationId, ReservationClose.Settle, actual, transaction, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => CloseAsync(reservationId, ReservationClose.Release, actual: null, transaction, cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var dead = new List<Guid>();
        await using (var scan = Cmd(
            $"""
            SELECT r.reservation_id FROM backwave_agent_budget_reservations r
            WHERE r.reservation_state = 0
              AND NOT EXISTS (SELECT 1 FROM backwave_jobs j
                              WHERE j.job_id = r.job_id AND j.state = {(int)JobState.Leased} AND j.attempt = r.attempt
                                AND j.lease_expiry > $leaseNow)
            ORDER BY r.sequence
            LIMIT $max
            """,
            connection))
        {
            scan.Parameters.AddWithValue("$leaseNow", SqliteValueCodec.ToTicks(now));
            scan.Parameters.AddWithValue("$max", Math.Min(limit, _options.Bounds.MaxPurgeBatch));
            await using var reader = await scan.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dead.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
            }
        }
        var reclaimed = 0;
        foreach (var reservationId in dead)
        {
            await using var transaction = connection.BeginWriteCancellable(cancellationToken);
            if (await CloseCoreAsync(connection, transaction, reservationId, ReservationClose.Reclaim, actual: null, cancellationToken)
                    .ConfigureAwait(false) == BudgetCloseResult.Closed)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                reclaimed++;
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        return reclaimed;
    }

    private async ValueTask<BudgetCloseResult> CloseAsync(
        Guid reservationId, ReservationClose close, long? actual, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        return await InWriteTransactionAsync(
            transaction,
            async (connection, ownOrCaller, _) =>
            {
                var result = await CloseCoreAsync(connection, ownOrCaller, reservationId, close, actual, cancellationToken).ConfigureAwait(false);
                return (result, result == BudgetCloseResult.Closed);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // A charge stops at the largest integer, where consumed stays: the CASE compares it with what is left, as
    // consumed plus it would turn into a real.
    private async ValueTask<BudgetCloseResult> CloseCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid reservationId, ReservationClose close, long? actual,
        CancellationToken cancellationToken)
    {
        ReservationState? state = null;
        long? bound = null;
        await using (var read = Cmd(
            "SELECT reservation_state, bound FROM backwave_agent_budget_reservations WHERE reservation_id = $reservationId",
            connection, transaction))
        {
            read.Parameters.AddWithValue("$reservationId", SqliteValueCodec.ToText(reservationId));
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                state = SqliteValueCodec.ToEnum<ReservationState>(reader.GetInt64(0));
                bound = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }
        var (result, charge, to) = Closing(close, actual, state, bound);
        if (result != BudgetCloseResult.Closed)
        {
            return result;
        }
        await using var write = Cmd(
            """
            UPDATE backwave_agent_budgets
            SET consumed = CASE WHEN $charge > 9223372036854775807 - consumed THEN 9223372036854775807
                                ELSE consumed + $charge END
            WHERE $charge <> 0 AND consumed <> 9223372036854775807
              AND budget_key IN (SELECT budget_key FROM backwave_agent_budget_reservation_lines WHERE reservation_id = $reservationId);
            UPDATE backwave_agent_budget_reservations SET reservation_state = $state WHERE reservation_id = $reservationId;
            UPDATE backwave_agent_budget_reservation_lines SET reservation_state = $state WHERE reservation_id = $reservationId
            """,
            connection, transaction);
        write.Parameters.AddWithValue("$reservationId", SqliteValueCodec.ToText(reservationId));
        write.Parameters.AddWithValue("$charge", charge);
        write.Parameters.AddWithValue("$state", (int)to);
        await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static (BudgetCloseResult Result, long Charge, ReservationState To) Closing(
        ReservationClose close, long? actual, ReservationState? from, long? bound)
    {
        var atBound = bound ?? 0;
        return (close, from) switch
        {
            (_, null) => (BudgetCloseResult.NotFound, 0, default),
            (ReservationClose.Settle, ReservationState.Reserved) => (BudgetCloseResult.Closed, actual ?? atBound, ReservationState.Settled),
            (ReservationClose.Settle, ReservationState.Reclaimed) => (BudgetCloseResult.Closed, (actual ?? atBound) - atBound, ReservationState.Settled),
            (ReservationClose.Release, ReservationState.Reserved) => (BudgetCloseResult.Closed, 0, ReservationState.Released),
            (ReservationClose.Reclaim, ReservationState.Reserved) => (BudgetCloseResult.Closed, atBound, ReservationState.Reclaimed),
            _ => (BudgetCloseResult.AlreadyClosed, 0, default),
        };
    }

    /// <inheritdoc/>
    public async ValueTask<BudgetSetResult> SetBudgetAsync(
        NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        budget.Validate(nameof(budget));
        return await InControlTransactionAsync(
            transaction, job, now, $"budget {budget.BudgetKey}",
            (connection, ownOrCaller) => SetBudgetCoreAsync(connection, ownOrCaller, budget, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(BudgetSetResult Result, bool Wrote)> SetBudgetCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, NewBudget budget, CancellationToken cancellationToken)
    {
        if (budget.WorkflowId is { } workflowId)
        {
            await using var current = Cmd(
                $"""
                SELECT w.workflow_id FROM {CurrentSegment} segment
                JOIN backwave_workflows w ON w.workflow_id = segment.workflow_id
                """,
                connection, transaction);
            current.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
            if (await current.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not string segment)
            {
                return (BudgetSetResult.NotFound, false);
            }
            budget = budget with { WorkflowId = SqliteValueCodec.ToGuid(segment) };
        }
        NewBudget? existing = null;
        await using (var read = Cmd(
            "SELECT mode, unit, limit_value, workflow_id FROM backwave_agent_budgets WHERE budget_key = $key", connection, transaction))
        {
            read.Parameters.AddWithValue("$key", budget.BudgetKey);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existing = new NewBudget
                {
                    BudgetKey = budget.BudgetKey,
                    Mode = SqliteValueCodec.ToEnum<BudgetMode>(reader.GetInt64(0)),
                    Unit = reader.GetString(1),
                    Limit = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    WorkflowId = reader.IsDBNull(3) ? null : SqliteValueCodec.ToGuid(reader.GetString(3)),
                };
            }
        }
        var result = Setting(budget, existing);
        if (result is not (BudgetSetResult.Created or BudgetSetResult.Changed))
        {
            return (result, false);
        }
        await using var write = Cmd(
            """
            INSERT INTO backwave_agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
            VALUES ($key, $mode, $unit, $limit, 0, $workflowId)
            ON CONFLICT (budget_key) DO UPDATE SET mode = excluded.mode, limit_value = excluded.limit_value
            """,
            connection, transaction);
        write.Parameters.AddWithValue("$key", budget.BudgetKey);
        write.Parameters.AddWithValue("$mode", (int)budget.Mode);
        write.Parameters.AddWithValue("$unit", budget.Unit);
        write.Parameters.AddWithValue("$limit", (object?)budget.Limit ?? DBNull.Value);
        write.Parameters.AddWithValue("$workflowId", IdOrNull(budget.WorkflowId));
        await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return (result, true);
    }

    private static BudgetSetResult Setting(NewBudget terms, NewBudget? existing)
        => existing is null ? BudgetSetResult.Created
            : existing.Unit != terms.Unit || existing.WorkflowId != terms.WorkflowId ? BudgetSetResult.Conflict
            : existing == terms ? BudgetSetResult.Unchanged
            : BudgetSetResult.Changed;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(
        IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budgetKeys);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(BudgetRows, connection);
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(budgetKeys));
        return await ReadAllAsync(command, ReadBudgetRow, cancellationToken).ConfigureAwait(false);
    }

    private static BudgetRow ReadBudgetRow(SqliteDataReader reader) => new()
    {
        BudgetKey = reader.GetString(0),
        Mode = SqliteValueCodec.ToEnum<BudgetMode>(reader.GetInt64(1)),
        Unit = reader.GetString(2),
        Limit = reader.IsDBNull(3) ? null : reader.GetInt64(3),
        Consumed = reader.GetInt64(4),
        WorkflowId = reader.IsDBNull(5) ? null : SqliteValueCodec.ToGuid(reader.GetString(5)),
        Reserved = ReservedOf(reader.GetInt64(6), reader.GetInt64(7)),
    };

    private static long ReservedOf(long high, long low) => (long)Int128.Min(((Int128)high << 32) + low, long.MaxValue);
}
