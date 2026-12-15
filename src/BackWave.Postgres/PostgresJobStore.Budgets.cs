using System.Data.Common;
using System.Text;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IBudgetStore
{
    // A budget with what its Reserved lines hold: an exact numeric sum of their bounds, read as the largest bigint
    // when it passes it.
    private const string BudgetRows =
        """
        SELECT b.budget_key, b.mode, b.unit, b.limit_value, b.consumed, b.workflow_id,
               (SELECT LEAST(COALESCE(sum(r.bound), 0), 9223372036854775807)::bigint
                FROM backwave.agent_budget_reservation_lines l
                JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                WHERE l.budget_key = b.budget_key AND l.reservation_state = 0)
        FROM backwave.agent_budgets b
        WHERE b.budget_key = ANY(@keys)
        ORDER BY b.budget_key
        """;

    private const string LiveAttempt =
        """
        WITH slot AS (
            SELECT 1 FROM backwave.jobs
            WHERE job_id = @jobId AND state = 2 AND attempt = @attempt AND lease_expiry > @leaseNow
            FOR SHARE
        )
        SELECT EXISTS (SELECT 1 FROM slot)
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
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return await InBudgetTransactionAsync(
            transaction,
            async (connection, ownOrCaller) =>
            {
                var result = await ReserveCoreAsync(connection, ownOrCaller, reservation, now, cancellationToken).ConfigureAwait(false);
                return (result, result is BudgetReserveResult.Reserved);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // The dispatch decision transaction. It locks the segment's workflows row FOR KEY SHARE first and holds it to the
    // commit, so the sweep cannot delete the segment under it. Then it takes each budget row in ascending key order:
    // a line that may create its budget inserts it or locks the row that has its key, and any other line locks its
    // row FOR UPDATE. The sums are read in a new statement after the locks, so they count every line that committed
    // before them, and no line of these budgets is added or closed until this transaction ends. The decision write
    // then takes the control epoch and the job row FOR SHARE, as it does on its own; without a decision the attempt
    // read takes the job row FOR SHARE. Both hold to the commit, so the checks still hold at a caller's commit.
    private async ValueTask<BudgetReserveResult> ReserveCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, BudgetReservation reservation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        NewBudget[] lines = [.. reservation.Lines.OrderBy(l => l.BudgetKey, StringComparer.Ordinal)];
        var locks = new StringBuilder("SELECT 1 FROM backwave.workflows WHERE workflow_id = @workflowId FOR KEY SHARE;");
        for (var i = 0; i < lines.Length; i++)
        {
            locks.AppendLine().Append(lines[i].WorkflowId is not { } owner || owner == reservation.WorkflowId
                ? "INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id) "
                    + $"VALUES (@key{i}, @mode{i}, @unit{i}, @limit{i}, 0, @owner{i}) "
                    + "ON CONFLICT (budget_key) DO UPDATE SET budget_key = EXCLUDED.budget_key WHERE false;"
                : $"SELECT 1 FROM backwave.agent_budgets WHERE budget_key = @key{i} FOR UPDATE;");
        }
        await using (var lockBudgets = Cmd(locks.ToString(), connection, transaction))
        {
            lockBudgets.Parameters.AddWithValue("workflowId", reservation.WorkflowId);
            for (var i = 0; i < lines.Length; i++)
            {
                lockBudgets.Parameters.AddWithValue($"key{i}", lines[i].BudgetKey);
                lockBudgets.Parameters.AddWithValue($"mode{i}", (int)lines[i].Mode);
                lockBudgets.Parameters.AddWithValue($"unit{i}", lines[i].Unit);
                lockBudgets.Parameters.AddWithValue($"limit{i}", (object?)lines[i].Limit ?? DBNull.Value);
                lockBudgets.Parameters.AddWithValue($"owner{i}", (object?)lines[i].WorkflowId ?? DBNull.Value);
            }
            await lockBudgets.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        var budgets = new Dictionary<string, BudgetRow>(StringComparer.Ordinal);
        bool exists;
        var live = true;
        await using (var read = Cmd(
            $"""
            {BudgetRows};
            SELECT EXISTS (SELECT 1 FROM backwave.agent_budget_reservations WHERE reservation_id = @reservationId);
            {(reservation.Decision is null ? LiveAttempt : "")}
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("keys", lines.Select(l => l.BudgetKey).ToArray());
            read.Parameters.AddWithValue("reservationId", reservation.ReservationId);
            read.Parameters.AddWithValue("jobId", reservation.JobId);
            read.Parameters.AddWithValue("attempt", reservation.Attempt);
            read.Parameters.AddWithValue("leaseNow", now.ToUniversalTime());
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = ReadBudgetRow(reader);
                budgets.Add(row.BudgetKey, row);
            }
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            exists = reader.GetBoolean(0);
            if (reservation.Decision is null)
            {
                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                live = reader.GetBoolean(0);
            }
        }
        GovernanceWriteResult? decided = reservation.Decision is { } decision
            ? await RecordDecisionCoreAsync(connection, transaction, decision, now, cancellationToken).ConfigureAwait(false)
            : null;

        var (result, drawn) = Reserving(reservation, live && decided != GovernanceWriteResult.AttemptNotLive, exists, decided, budgets);
        if (result is not BudgetReserveResult.Reserved)
        {
            return result;
        }
        // A reserve of the same id that committed since the read above leaves this one nothing to insert.
        await using var insert = Cmd(
            """
            WITH reservation AS (
                INSERT INTO backwave.agent_budget_reservations (reservation_id, workflow_id, job_id, attempt, bound, reservation_state)
                VALUES (@reservationId, @workflowId, @jobId, @attempt, @bound, 0)
                ON CONFLICT (reservation_id) DO NOTHING
                RETURNING reservation_id
            ),
            lines AS (
                INSERT INTO backwave.agent_budget_reservation_lines (reservation_id, budget_key, reservation_state)
                SELECT r.reservation_id, d.key, 0 FROM reservation r CROSS JOIN unnest(@drawn::text[]) AS d(key)
            )
            SELECT count(*) FROM reservation
            """,
            connection, transaction);
        insert.Parameters.AddWithValue("reservationId", reservation.ReservationId);
        insert.Parameters.AddWithValue("workflowId", reservation.WorkflowId);
        insert.Parameters.AddWithValue("jobId", reservation.JobId);
        insert.Parameters.AddWithValue("attempt", reservation.Attempt);
        insert.Parameters.AddWithValue("bound", (object?)reservation.Bound ?? DBNull.Value);
        insert.Parameters.AddWithValue("drawn", drawn);
        return (long)(await insert.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))! == 1
            ? result
            : new BudgetReserveResult.AlreadyReserved();
    }

    // The first result that applies, in the order the contract checks them, over the budgets as locked, with the keys
    // the reservation draws on when it fits. Every line that may create its budget has its row by now, so a key with
    // no row is another workflow's budget that is absent, and its line is skipped. A line whose budget counts another
    // unit throws, at its place in key order.
    private static (BudgetReserveResult Result, string[] Drawn) Reserving(
        BudgetReservation reservation, bool live, bool exists, GovernanceWriteResult? decided, IReadOnlyDictionary<string, BudgetRow> budgets)
    {
        if (!live)
        {
            return (new BudgetReserveResult.AttemptNotLive(), []);
        }
        if (exists)
        {
            return (new BudgetReserveResult.AlreadyReserved(), []);
        }
        if (BudgetReserveResult.RefusalOf(decided) is { } refused)
        {
            return (refused, []);
        }
        var drawn = new List<string>();
        foreach (var line in reservation.Lines.OrderBy(l => l.BudgetKey, StringComparer.Ordinal))
        {
            if (!budgets.TryGetValue(line.BudgetKey, out var budget))
            {
                continue;
            }
            if (budget.Unit != line.Unit)
            {
                throw new ArgumentException(
                    $"Budget {line.BudgetKey} counts {budget.Unit}, and the reservation draws {line.Unit}.", nameof(reservation));
            }
            if (budget.Denial(reservation.Bound) is { } denial)
            {
                return (new BudgetReserveResult.Denied(line.BudgetKey, denial), []);
            }
            drawn.Add(line.BudgetKey);
        }
        return (new BudgetReserveResult.Reserved(), [.. drawn]);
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var dead = new List<Guid>();
        await using (var scan = Cmd(
            """
            SELECT r.reservation_id FROM backwave.agent_budget_reservations r
            WHERE r.reservation_state = 0
              AND NOT EXISTS (SELECT 1 FROM backwave.jobs j
                              WHERE j.job_id = r.job_id AND j.state = 2 AND j.attempt = r.attempt AND j.lease_expiry > @leaseNow)
            ORDER BY r.sequence
            LIMIT @max
            """,
            connection))
        {
            scan.Parameters.AddWithValue("leaseNow", now.ToUniversalTime());
            scan.Parameters.AddWithValue("max", Math.Min(limit, _options.Bounds.MaxPurgeBatch));
            await using var reader = await scan.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dead.Add(reader.GetGuid(0));
            }
        }
        var reclaimed = 0;
        foreach (var reservationId in dead)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (await CloseCoreAsync(connection, transaction, reservationId, ReservationClose.Reclaim, actual: null, cancellationToken)
                    .ConfigureAwait(false) == BudgetCloseResult.Closed)
            {
                await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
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
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return await InBudgetTransactionAsync(
            transaction,
            async (connection, ownOrCaller) =>
            {
                var result = await CloseCoreAsync(connection, ownOrCaller, reservationId, close, actual, cancellationToken).ConfigureAwait(false);
                return (result, result == BudgetCloseResult.Closed);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // Locks the reservation's budget rows in ascending key order and then the reservation row, and reads its state
    // again under the locks, so a settle, a release, the reclaim, and the sweep close it once whatever closed it
    // since the caller found it.
    private async ValueTask<BudgetCloseResult> CloseCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid reservationId, ReservationClose close, long? actual,
        CancellationToken cancellationToken)
    {
        ReservationState? state = null;
        long? bound = null;
        await using (var lockRows = Cmd(
            """
            SELECT 1 FROM backwave.agent_budgets b
            WHERE b.budget_key IN (
                SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l WHERE l.reservation_id = @reservationId)
            ORDER BY b.budget_key
            FOR UPDATE;
            SELECT reservation_state, bound FROM backwave.agent_budget_reservations WHERE reservation_id = @reservationId FOR UPDATE
            """,
            connection, transaction))
        {
            lockRows.Parameters.AddWithValue("reservationId", reservationId);
            await using var reader = await lockRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                state = (ReservationState)reader.GetInt32(0);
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
            UPDATE backwave.agent_budgets b
            SET consumed = LEAST(b.consumed::numeric + @charge, 9223372036854775807)::bigint
            WHERE @charge <> 0 AND b.consumed <> 9223372036854775807
              AND b.budget_key IN (
                  SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l WHERE l.reservation_id = @reservationId);
            UPDATE backwave.agent_budget_reservations SET reservation_state = @state WHERE reservation_id = @reservationId;
            UPDATE backwave.agent_budget_reservation_lines SET reservation_state = @state WHERE reservation_id = @reservationId
            """,
            connection, transaction);
        write.Parameters.AddWithValue("reservationId", reservationId);
        write.Parameters.AddWithValue("charge", charge);
        write.Parameters.AddWithValue("state", (int)to);
        await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // What a close does to a reservation in a state: its result and, when it closes it, the charge on each of its
    // budgets and the state it moves to. A settle charges the actual, or the bound when it reported none, less the
    // bound when a reclaim charged that already.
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

    // A run-scoped budget takes the inbox row of its workflow's run first and lands on the run's current segment,
    // read under that lock, so a continuation either moves it or commits before it. It holds the segment's
    // workflows row FOR KEY SHARE to the commit, as a reserve does, so the sweep cannot delete the segment under
    // it. The upsert inserts the budget or locks the row that has its key.
    private async ValueTask<(BudgetSetResult Result, bool Wrote)> SetBudgetCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, NewBudget budget, CancellationToken cancellationToken)
    {
        if (budget.WorkflowId is { } workflowId)
        {
            await using var current = Cmd(
                TakeInbox(RunOf("@workflowId")) +
                $"""
                SELECT w.workflow_id FROM {CurrentSegment} current
                JOIN backwave.workflows w ON w.workflow_id = current.workflow_id
                FOR KEY SHARE OF w
                """,
                connection, transaction);
            current.Parameters.AddWithValue("workflowId", workflowId);
            await using var reader = await current.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (BudgetSetResult.NotFound, false);
            }
            budget = budget with { WorkflowId = reader.GetGuid(0) };
        }
        bool created;
        NewBudget existing;
        await using (var upsert = Cmd(
            """
            INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
            VALUES (@key, @mode, @unit, @limit, 0, @workflowId)
            ON CONFLICT (budget_key) DO UPDATE SET budget_key = EXCLUDED.budget_key WHERE false
            RETURNING 1;
            SELECT mode, unit, limit_value, workflow_id FROM backwave.agent_budgets WHERE budget_key = @key
            """,
            connection, transaction))
        {
            upsert.Parameters.AddWithValue("key", budget.BudgetKey);
            upsert.Parameters.AddWithValue("mode", (int)budget.Mode);
            upsert.Parameters.AddWithValue("unit", budget.Unit);
            upsert.Parameters.AddWithValue("limit", (object?)budget.Limit ?? DBNull.Value);
            upsert.Parameters.AddWithValue("workflowId", (object?)budget.WorkflowId ?? DBNull.Value);
            await using var reader = await upsert.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            created = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            existing = new NewBudget
            {
                BudgetKey = budget.BudgetKey,
                Mode = (BudgetMode)reader.GetInt32(0),
                Unit = reader.GetString(1),
                Limit = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                WorkflowId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
            };
        }
        var result = created ? BudgetSetResult.Created : Setting(budget, existing);
        if (result == BudgetSetResult.Changed)
        {
            await using var change = Cmd(
                "UPDATE backwave.agent_budgets SET mode = @mode, limit_value = @limit WHERE budget_key = @key", connection, transaction);
            change.Parameters.AddWithValue("key", budget.BudgetKey);
            change.Parameters.AddWithValue("mode", (int)budget.Mode);
            change.Parameters.AddWithValue("limit", (object?)budget.Limit ?? DBNull.Value);
            await change.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return (result, result is BudgetSetResult.Created or BudgetSetResult.Changed);
    }

    private static BudgetSetResult Setting(NewBudget terms, NewBudget existing)
        => existing.Unit != terms.Unit || existing.WorkflowId != terms.WorkflowId ? BudgetSetResult.Conflict
            : existing == terms ? BudgetSetResult.Unchanged
            : BudgetSetResult.Changed;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(
        IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budgetKeys);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(BudgetRows, connection);
        command.Parameters.AddWithValue("keys", budgetKeys.ToArray());
        var rows = new List<BudgetRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadBudgetRow(reader));
        }
        return rows;
    }

    // The sweep's part of the segments it locked and found empty, before their workflows rows go. It locks, in
    // ascending key order, their run-scoped budget rows and the budget rows of their Reserved reservations, then
    // their reservation rows, and charges each reservation still Reserved at its bound, as the reclaim does, so a
    // shared budget keeps what a dead attempt may have spent. Then it deletes the run-scoped budget rows, the lines,
    // and the reservations itself, in that order: a cascade from the workflows row would take the lines first and
    // deadlock with a reclaim. The keys are gathered into an array first, so each source seeks its index and the
    // lock seeks the primary key, also for a full batch of segments.
    private async Task PurgeSegmentBudgetsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] segments, CancellationToken cancellationToken)
    {
        await using var purge = Cmd(
            """
            SELECT 1 FROM backwave.agent_budgets b
            WHERE b.budget_key = ANY(ARRAY(
                SELECT budget_key FROM backwave.agent_budgets WHERE workflow_id = ANY(@segments)
                UNION
                SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l
                JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                WHERE r.workflow_id = ANY(@segments) AND r.reservation_state = 0))
            ORDER BY b.budget_key
            FOR UPDATE;
            SELECT 1 FROM backwave.agent_budget_reservations WHERE workflow_id = ANY(@segments) ORDER BY reservation_id FOR UPDATE;
            UPDATE backwave.agent_budgets b
            SET consumed = LEAST(b.consumed::numeric + c.charge, 9223372036854775807)::bigint
            FROM (SELECT l.budget_key, sum(r.bound) AS charge
                  FROM backwave.agent_budget_reservation_lines l
                  JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                  WHERE r.workflow_id = ANY(@segments) AND r.reservation_state = 0
                  GROUP BY l.budget_key) c
            WHERE b.budget_key = c.budget_key AND c.charge > 0 AND b.consumed <> 9223372036854775807;
            DELETE FROM backwave.agent_budgets WHERE workflow_id = ANY(@segments);
            DELETE FROM backwave.agent_budget_reservation_lines l
            USING backwave.agent_budget_reservations r
            WHERE l.reservation_id = r.reservation_id AND r.workflow_id = ANY(@segments);
            DELETE FROM backwave.agent_budget_reservations WHERE workflow_id = ANY(@segments)
            """,
            connection, transaction);
        purge.Parameters.AddWithValue("segments", segments);
        await purge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // Runs one budget write in the caller's transaction or in one of its own. A refusal or an argument error can come
    // after a write, such as a budget a reserve created or the decision it recorded, so it takes the write back: a
    // rollback of its own transaction, or of a savepoint in the caller's.
    private async ValueTask<T> InBudgetTransactionAsync<T>(
        DbTransaction? transaction, Func<NpgsqlConnection, NpgsqlTransaction, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            await callerTransaction.SaveAsync("budget_write", cancellationToken).ConfigureAwait(false);
            (T Result, bool Wrote) enlisted;
            try
            {
                enlisted = await write(callerConnection, callerTransaction).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                await callerTransaction.RollbackAsync("budget_write", cancellationToken).ConfigureAwait(false);
                throw;
            }
            if (enlisted.Wrote)
            {
                await callerTransaction.ReleaseAsync("budget_write", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await callerTransaction.RollbackAsync("budget_write", cancellationToken).ConfigureAwait(false);
            }
            return enlisted.Result;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (result, wrote) = await write(connection, ownTransaction).ConfigureAwait(false);
        if (wrote)
        {
            await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private static BudgetRow ReadBudgetRow(NpgsqlDataReader reader) => new()
    {
        BudgetKey = reader.GetString(0),
        Mode = (BudgetMode)reader.GetInt32(1),
        Unit = reader.GetString(2),
        Limit = reader.IsDBNull(3) ? null : reader.GetInt64(3),
        Consumed = reader.GetInt64(4),
        WorkflowId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
        Reserved = reader.GetInt64(6),
    };
}
