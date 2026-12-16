using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Oracle;

// Every write of a budget locks the budget rows it touches one statement per row, in ascending ordinal key order,
// and then the reservation row: Oracle locks the rows of one FOR UPDATE in no defined order. A budget key is visible
// ASCII, so the ordinal sort in C# is the binary compare of the database. No holder of a budget row locks a job row
// after it: the dispatch transaction holds the slot's job row while it waits for the budget rows. So the settle, the
// release, the reclaim, and the sweep read an attempt without a lock, which is safe because a dead attempt never
// becomes live again.
public sealed partial class OracleJobStore : IBudgetStore
{
    // The segment's workflows row, FOR UPDATE: Oracle has no shared row lock, so dispatch runs one transaction at a
    // time per segment. A reservation whose job has no workflow names no row and locks nothing.
    private const string LockSegment =
        """
        FOR segment IN (SELECT 1 FROM backwave.workflows WHERE workflow_id = :workflowId FOR UPDATE) LOOP
            NULL;
        END LOOP;
        """;

    // Locks the budget rows that the :keys table names, one statement per row in the order of the table, which
    // every caller sorts ordinally. A key with no row locks nothing.
    private const string LockBudgetRows =
        """
        FOR i IN 1 .. :keyCount LOOP
            FOR budget IN (SELECT 1 FROM backwave.agent_budgets WHERE budget_key = :keys(i) FOR UPDATE) LOOP
                NULL;
            END LOOP;
        END LOOP;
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

    // A budget with what its Reserved lines hold: the exact NUMBER sum of their bounds, read as the largest 64-bit
    // value when it passes it.
    private static string BudgetRows(string keys) =>
        $"""
        SELECT b.budget_key, b.budget_mode, b.unit, b.limit_value, b.consumed, b.workflow_id,
               LEAST(NVL((SELECT SUM(r.bound) FROM backwave.agent_budget_reservation_lines l
                          JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                          WHERE l.budget_key = b.budget_key AND l.reservation_state = 0), 0), 9223372036854775807)
        FROM backwave.agent_budgets b
        WHERE b.budget_key IN ({keys})
        """;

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
        return await InBudgetTransactionAsync(
            transaction,
            async (connection, ownOrCaller) =>
            {
                var result = await ReserveCoreAsync(connection, ownOrCaller, reservation, now, cancellationToken).ConfigureAwait(false);
                return (result, result is BudgetReserveResult.Reserved);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // The dispatch decision transaction. It locks, each to the commit: the control epoch's SHARE table lock when it
    // funds a decision, the segment's workflows row, the slot's job row with the attempt-live read under it, and then
    // each budget row in ascending ordinal key order. The epoch comes first, unlike on Postgres: a lift holds the
    // epoch row and waits for its control row, and a cancel mark while the control is active holds the control row
    // and waits for the workflows row, so a reserve that asked for the epoch while it held the workflows row would
    // close a cycle with them. The sums and the reservation's existence are read in new statements after the locks,
    // so they count every line that committed before them, and no line of these budgets is added or closed until
    // this transaction ends. Then the decision takes its approval row and writes its record.
    private async ValueTask<BudgetReserveResult> ReserveCoreAsync(
        OracleConnection connection, OracleTransaction transaction, BudgetReservation reservation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var live = await LockLiveAttemptAsync(
            connection, transaction, (reservation.Decision is null ? "" : EpochShareLock) + LockSegment,
            [Raw("workflowId", reservation.WorkflowId)], reservation.JobId, reservation.Attempt, now, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("budget-reserve", cancellationToken).ConfigureAwait(false);
        var exists = await LockReserveBudgetsAsync(connection, transaction, reservation, cancellationToken).ConfigureAwait(false);
        var budgets = (await ReadBudgetsAsync(connection, transaction, [.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken)
            .ConfigureAwait(false)).ToDictionary(b => b.BudgetKey, StringComparer.Ordinal);
        GovernanceWriteResult? decided = live && !exists && reservation.Decision is { } decision
            ? await DecideUnderLocksAsync(connection, transaction, decision, now, cancellationToken).ConfigureAwait(false)
            : null;

        var (result, drawn) = Reserving(reservation, live, exists, decided, budgets);
        if (result is not BudgetReserveResult.Reserved)
        {
            return result;
        }
        return await InsertReservationAsync(connection, transaction, reservation, drawn, cancellationToken).ConfigureAwait(false)
            ? result
            : new BudgetReserveResult.AlreadyReserved();
    }

    // Takes each budget row of the reservation's lines, one statement per row. A line that may create its budget
    // inserts it when it is absent; an insert of the key by another transaction fails this one with ORA-00001, and
    // the next pass locks the row that won.
    private async ValueTask<bool> LockReserveBudgetsAsync(
        OracleConnection connection, OracleTransaction transaction, BudgetReservation reservation, CancellationToken cancellationToken)
    {
        NewBudget[] lines = [.. reservation.Lines.OrderBy(l => l.BudgetKey, StringComparer.Ordinal)];
        var exists = OutLong("exists");
        await using var command = Cmd(
            """
            DECLARE
                present NUMBER;
            BEGIN
                FOR i IN 1 .. :keyCount LOOP
                    LOOP
                        BEGIN
                            SELECT 1 INTO present FROM backwave.agent_budgets WHERE budget_key = :keys(i) FOR UPDATE;
                            EXIT;
                        EXCEPTION
                            WHEN NO_DATA_FOUND THEN
                                EXIT WHEN :creates(i) = 0;
                                BEGIN
                                    INSERT INTO backwave.agent_budgets (budget_key, budget_mode, unit, limit_value, consumed, workflow_id)
                                    VALUES (:keys(i), :modes(i), :units(i), :limits(i), 0, :owners(i));
                                    EXIT;
                                EXCEPTION
                                    WHEN DUP_VAL_ON_INDEX THEN
                                        NULL;
                                END;
                        END;
                    END LOOP;
                END LOOP;
                SELECT COUNT(*) INTO :exists FROM backwave.agent_budget_reservations WHERE reservation_id = :reservationId;
            END;
            """,
            connection, transaction);
        AddBudgetKeys(command, [.. lines.Select(l => l.BudgetKey)]);
        // A line whose terms name another run's budget never creates it: that run has no budget.
        command.Parameters.Add(IntTable("creates", [.. lines.Select(l => l.WorkflowId is not { } owner || owner == reservation.WorkflowId ? 1 : 0)]));
        command.Parameters.Add(IntTable("modes", [.. lines.Select(l => (int)l.Mode)]));
        command.Parameters.Add(StrTable("units", [.. lines.Select(l => l.Unit)], NewBudget.MaxUnitLength));
        command.Parameters.Add(LongNTable("limits", [.. lines.Select(l => l.Limit)]));
        command.Parameters.Add(RawNTable("owners", [.. lines.Select(l => l.WorkflowId)]));
        command.Parameters.Add(Raw("reservationId", reservation.ReservationId));
        command.Parameters.Add(exists);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return ((OracleDecimal)exists.Value).ToInt64() > 0;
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

    // A reserve of the same id that committed since the read under the locks fails the insert with ORA-00001 and
    // leaves this one nothing to write.
    private async ValueTask<bool> InsertReservationAsync(
        OracleConnection connection, OracleTransaction transaction, BudgetReservation reservation, string[] drawn,
        CancellationToken cancellationToken)
    {
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.agent_budget_reservations (reservation_id, workflow_id, job_id, attempt, bound, reservation_state)
            VALUES (:reservationId, :workflowId, :jobId, :attempt, :bound, 0)
            """,
            connection, transaction))
        {
            insert.Parameters.Add(Raw("reservationId", reservation.ReservationId));
            insert.Parameters.Add(Raw("workflowId", reservation.WorkflowId));
            insert.Parameters.Add(Raw("jobId", reservation.JobId));
            insert.Parameters.Add(Int("attempt", reservation.Attempt));
            insert.Parameters.Add(LongN("bound", reservation.Bound));
            try
            {
                await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OracleException exception) when (IsDuplicate(exception))
            {
                return false;
            }
        }
        if (drawn.Length > 0)
        {
            await using var lines = Cmd(
                """
                INSERT INTO backwave.agent_budget_reservation_lines (reservation_id, budget_key, reservation_state)
                VALUES (:reservationId, :budgetKey, 0)
                """,
                connection, transaction);
            lines.ArrayBindCount = drawn.Length;
            lines.Parameters.Add(RawArray("reservationId", [.. drawn.Select(_ => reservation.ReservationId)]));
            lines.Parameters.Add(new OracleParameter("budgetKey", OracleDbType.Varchar2) { Value = drawn });
            await lines.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return true;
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
            """
            SELECT reservation_id FROM (
                SELECT r.reservation_id FROM backwave.agent_budget_reservations r
                WHERE r.reservation_state = 0
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j
                                  WHERE j.job_id = r.job_id AND j.state = 2 AND j.attempt = r.attempt AND j.lease_expiry > :leaseNow)
                ORDER BY r.sequence)
            WHERE ROWNUM <= :max
            """,
            connection))
        {
            scan.Parameters.Add(Tstz("leaseNow", now));
            scan.Parameters.Add(Int("max", Math.Min(limit, options.Bounds.MaxPurgeBatch)));
            await using var reader = (OracleDataReader)await scan.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dead.Add(ReadGuid(reader, 0));
            }
        }
        var reclaimed = 0;
        foreach (var reservationId in dead)
        {
            await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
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

    private ValueTask<BudgetCloseResult> CloseAsync(
        Guid reservationId, ReservationClose close, long? actual, DbTransaction? transaction, CancellationToken cancellationToken)
        => InBudgetTransactionAsync(
            transaction,
            async (connection, ownOrCaller) =>
            {
                var result = await CloseCoreAsync(connection, ownOrCaller, reservationId, close, actual, cancellationToken).ConfigureAwait(false);
                return (result, result == BudgetCloseResult.Closed);
            },
            cancellationToken);

    // Locks the reservation's budget rows in ascending key order and then the reservation row, and reads its state
    // again in a new statement under the locks, so a settle, a release, the reclaim, and the sweep close it once
    // whatever closed it since the caller found it. A reservation's lines never change, so a plain read finds its
    // keys. Every charge is computed in NUMBER and clamped to the largest 64-bit value.
    private async ValueTask<BudgetCloseResult> CloseCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid reservationId, ReservationClose close, long? actual,
        CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        await using (var read = Cmd(
            "SELECT budget_key FROM backwave.agent_budget_reservation_lines WHERE reservation_id = :reservationId",
            connection, transaction))
        {
            read.Parameters.Add(Raw("reservationId", reservationId));
            await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }
        }
        keys.Sort(StringComparer.Ordinal);

        var state = OutLong("state");
        var bound = OutLong("bound");
        await using (var lockRows = Cmd(
            $"""
            BEGIN
                {(keys.Count > 0 ? LockBudgetRows : "")}
                FOR reservation IN (
                    SELECT 1 FROM backwave.agent_budget_reservations WHERE reservation_id = :reservationId FOR UPDATE) LOOP
                    NULL;
                END LOOP;
                SELECT reservation_state, bound INTO :state, :bound
                FROM backwave.agent_budget_reservations WHERE reservation_id = :reservationId;
            EXCEPTION
                WHEN NO_DATA_FOUND THEN
                    :state := NULL;
                    :bound := NULL;
            END;
            """,
            connection, transaction))
        {
            if (keys.Count > 0)
            {
                AddBudgetKeys(lockRows, keys);
            }
            lockRows.Parameters.Add(Raw("reservationId", reservationId));
            lockRows.Parameters.Add(state);
            lockRows.Parameters.Add(bound);
            await lockRows.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        var (result, charge, to) = Closing(
            close, actual, NullableLong(state) is { } from ? (ReservationState)from : null, NullableLong(bound));
        if (result != BudgetCloseResult.Closed)
        {
            return result;
        }
        await using var write = Cmd(
            """
            BEGIN
                UPDATE backwave.agent_budgets
                SET consumed = LEAST(consumed + :charge, 9223372036854775807)
                WHERE :charge <> 0 AND consumed <> 9223372036854775807
                  AND budget_key IN (
                      SELECT budget_key FROM backwave.agent_budget_reservation_lines WHERE reservation_id = :reservationId);
                UPDATE backwave.agent_budget_reservations SET reservation_state = :state WHERE reservation_id = :reservationId;
                UPDATE backwave.agent_budget_reservation_lines SET reservation_state = :state WHERE reservation_id = :reservationId;
            END;
            """,
            connection, transaction);
        write.Parameters.Add(Long("charge", charge));
        write.Parameters.Add(Raw("reservationId", reservationId));
        write.Parameters.Add(Int("state", (int)to));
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
    // read under that lock, so a continuation either moves it or commits before it. It locks the segment's
    // workflows row FOR UPDATE to the commit, as a reserve does, so the sweep cannot delete the segment under it.
    // The budget row is inserted, or locked when it is there, and read in a new statement under the lock.
    private async ValueTask<(BudgetSetResult Result, bool Wrote)> SetBudgetCoreAsync(
        OracleConnection connection, OracleTransaction transaction, NewBudget budget, CancellationToken cancellationToken)
    {
        if (budget.WorkflowId is { } workflowId)
        {
            await TakeInboxAsync(connection, transaction, RunOf(":workflowId"), Raw("workflowId", workflowId), cancellationToken)
                .ConfigureAwait(false);
            await using var current = Cmd(
                $"SELECT w.workflow_id FROM backwave.workflows w WHERE w.workflow_id = {CurrentSegment(":workflowId")} FOR UPDATE",
                connection, transaction);
            current.Parameters.Add(Raw("workflowId", workflowId));
            if (await current.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not byte[] segment)
            {
                return (BudgetSetResult.NotFound, false);
            }
            budget = budget with { WorkflowId = new Guid(segment) };
        }

        var created = OutLong("created");
        var mode = OutLong("storedMode");
        var unit = new OracleParameter("storedUnit", OracleDbType.Varchar2, NewBudget.MaxUnitLength) { Direction = ParameterDirection.Output };
        var limit = OutLong("storedLimit");
        var owner = new OracleParameter("storedOwner", OracleDbType.Raw, 16) { Direction = ParameterDirection.Output };
        await using (var upsert = Cmd(
            """
            DECLARE
                present NUMBER;
            BEGIN
                :created := 0;
                LOOP
                    BEGIN
                        SELECT 1 INTO present FROM backwave.agent_budgets WHERE budget_key = :key FOR UPDATE;
                        EXIT;
                    EXCEPTION
                        WHEN NO_DATA_FOUND THEN
                            BEGIN
                                INSERT INTO backwave.agent_budgets (budget_key, budget_mode, unit, limit_value, consumed, workflow_id)
                                VALUES (:key, :newMode, :newUnit, :newLimit, 0, :newOwner);
                                :created := 1;
                                EXIT;
                            EXCEPTION
                                WHEN DUP_VAL_ON_INDEX THEN
                                    NULL;
                            END;
                    END;
                END LOOP;
                SELECT budget_mode, unit, limit_value, workflow_id INTO :storedMode, :storedUnit, :storedLimit, :storedOwner
                FROM backwave.agent_budgets WHERE budget_key = :key;
            END;
            """,
            connection, transaction))
        {
            upsert.Parameters.Add(Str("key", budget.BudgetKey));
            upsert.Parameters.Add(Int("newMode", (int)budget.Mode));
            upsert.Parameters.Add(Str("newUnit", budget.Unit));
            upsert.Parameters.Add(LongN("newLimit", budget.Limit));
            upsert.Parameters.Add(RawN("newOwner", budget.WorkflowId));
            upsert.Parameters.AddRange(new[] { created, mode, unit, limit, owner });
            await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        var existing = new NewBudget
        {
            BudgetKey = budget.BudgetKey,
            Mode = (BudgetMode)NullableLong(mode)!.Value,
            Unit = unit.Value.ToString()!,
            Limit = NullableLong(limit),
            WorkflowId = owner.Value is OracleBinary { IsNull: false } stored ? new Guid(stored.Value) : null,
        };
        var result = NullableLong(created) == 1 ? BudgetSetResult.Created : Setting(budget, existing);
        if (result == BudgetSetResult.Changed)
        {
            await using var change = Cmd(
                "UPDATE backwave.agent_budgets SET budget_mode = :newMode, limit_value = :newLimit WHERE budget_key = :key", connection, transaction);
            change.Parameters.Add(Int("newMode", (int)budget.Mode));
            change.Parameters.Add(LongN("newLimit", budget.Limit));
            change.Parameters.Add(Str("key", budget.BudgetKey));
            await change.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return (result, result is BudgetSetResult.Created or BudgetSetResult.Changed);
    }

    private static BudgetSetResult Setting(NewBudget terms, NewBudget existing)
        => existing.Unit != terms.Unit || existing.WorkflowId != terms.WorkflowId ? BudgetSetResult.Conflict
            : existing == terms ? BudgetSetResult.Unchanged
            : BudgetSetResult.Changed;

    // A run's own budgets, one statement per row in ascending ordinal key order, each created with consumed 0. A
    // key that is there already keeps its spend, and takes these terms when it is this run's budget in the same
    // unit, as a set would change it. A budget of another run or unit is left as it is.
    private async ValueTask CreateRunBudgetsAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, NewBudget[] owned, CancellationToken cancellationToken)
    {
        NewBudget[] sorted = [.. owned.OrderBy(b => b.BudgetKey, StringComparer.Ordinal)];
        await using var command = Cmd(
            """
            BEGIN
                FOR i IN 1 .. :keyCount LOOP
                    BEGIN
                        INSERT INTO backwave.agent_budgets (budget_key, budget_mode, unit, limit_value, consumed, workflow_id)
                        VALUES (:keys(i), :modes(i), :units(i), :limits(i), 0, :workflowId);
                    EXCEPTION
                        WHEN DUP_VAL_ON_INDEX THEN
                            UPDATE backwave.agent_budgets SET budget_mode = :modes(i), limit_value = :limits(i)
                            WHERE budget_key = :keys(i) AND workflow_id = :workflowId AND unit = :units(i);
                    END;
                END LOOP;
            END;
            """,
            connection, transaction);
        AddBudgetKeys(command, [.. sorted.Select(b => b.BudgetKey)]);
        command.Parameters.Add(IntTable("modes", [.. sorted.Select(b => (int)b.Mode)]));
        command.Parameters.Add(StrTable("units", [.. sorted.Select(b => b.Unit)], NewBudget.MaxUnitLength));
        command.Parameters.Add(LongNTable("limits", [.. sorted.Select(b => b.Limit)]));
        command.Parameters.Add(Raw("workflowId", workflowId));
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(
        IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budgetKeys);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        string[] keys = [.. budgetKeys.Distinct(StringComparer.Ordinal)];
        if (keys.Length == 0)
        {
            return [];
        }
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // More keys than one IN list holds are read by several statements, which a serializable transaction keeps
        // one consistent read.
        await using var transaction = keys.Length > MaxInListIds
            ? (OracleTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false)
            : null;
        return await ReadBudgetsAsync(connection, transaction, keys, cancellationToken).ConfigureAwait(false);
    }

    // The budgets with these keys, in ascending ordinal key order. Sorted here, not by the database: Oracle sorts
    // text by the session's NLS_SORT.
    private async ValueTask<List<BudgetRow>> ReadBudgetsAsync(
        OracleConnection connection, OracleTransaction? transaction, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        var rows = new List<BudgetRow>();
        foreach (var slice in keys.Chunk(MaxInListIds))
        {
            await using var command = Cmd(BudgetRows(ParameterList("k", slice.Length)), connection, transaction);
            for (var i = 0; i < slice.Length; i++)
            {
                command.Parameters.Add(Str($"k{i}", slice[i]));
            }
            await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new BudgetRow
                {
                    BudgetKey = reader.GetString(0),
                    Mode = (BudgetMode)reader.GetInt32(1),
                    Unit = reader.GetString(2),
                    Limit = reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    Consumed = reader.GetInt64(4),
                    WorkflowId = reader.IsDBNull(5) ? null : ReadGuid(reader, 5),
                    Reserved = reader.GetInt64(6),
                });
            }
        }
        rows.Sort(static (a, b) => string.CompareOrdinal(a.BudgetKey, b.BudgetKey));
        return rows;
    }

    // The sweep's part of the segments it locked and found empty, before their workflows rows go. It locks, in
    // ascending key order, their run-scoped budget rows and the budget rows of their Reserved reservations, then
    // their reservation rows, and charges each reservation still Reserved at its bound, as the reclaim does, so a
    // shared budget keeps what a dead attempt may have spent. Then it deletes the run-scoped budget rows, the lines,
    // and the reservations. Every key of every segment is locked before any reservation row, so a batch larger than
    // one IN list keeps the one key order.
    private async Task PurgeSegmentBudgetsAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyList<Guid> segments, CancellationToken cancellationToken)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var slice in segments.Chunk(MaxInListIds))
        {
            var ids = ParameterList("w", slice.Length);
            await using var read = Cmd(
                $"""
                SELECT budget_key FROM backwave.agent_budgets WHERE workflow_id IN ({ids})
                UNION
                SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l
                JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                WHERE r.workflow_id IN ({ids}) AND r.reservation_state = 0
                """,
                connection, transaction);
            AddIdList(read, "w", slice);
            await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }
        }
        if (keys.Count > 0)
        {
            await using var lockKeys = Cmd($"BEGIN {LockBudgetRows} END;", connection, transaction);
            AddBudgetKeys(lockKeys, [.. keys]);
            await lockKeys.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var slice in segments.Chunk(MaxInListIds))
        {
            var ids = ParameterList("w", slice.Length);
            await using var purge = Cmd(
                $"""
                BEGIN
                    FOR reservation IN (
                        SELECT 1 FROM backwave.agent_budget_reservations WHERE workflow_id IN ({ids}) FOR UPDATE) LOOP
                        NULL;
                    END LOOP;
                    UPDATE backwave.agent_budgets b
                    SET consumed = LEAST(
                        b.consumed + (SELECT NVL(SUM(r.bound), 0)
                                      FROM backwave.agent_budget_reservation_lines l
                                      JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                                      WHERE l.budget_key = b.budget_key AND r.workflow_id IN ({ids}) AND r.reservation_state = 0),
                        9223372036854775807)
                    WHERE b.consumed <> 9223372036854775807
                      AND b.budget_key IN (
                          SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l
                          JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
                          WHERE r.workflow_id IN ({ids}) AND r.reservation_state = 0 AND r.bound > 0);
                    DELETE FROM backwave.agent_budgets WHERE workflow_id IN ({ids});
                    DELETE FROM backwave.agent_budget_reservation_lines
                    WHERE reservation_id IN (SELECT reservation_id FROM backwave.agent_budget_reservations WHERE workflow_id IN ({ids}));
                    DELETE FROM backwave.agent_budget_reservations WHERE workflow_id IN ({ids});
                END;
                """,
                connection, transaction);
            AddIdList(purge, "w", slice);
            await purge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Runs one budget write in the caller's transaction or in one of its own. A refusal or an argument error can come
    // after a write, such as a budget a reserve created or the decision it recorded, so it takes the write back: a
    // rollback of its own transaction, or of a savepoint in the caller's, which also releases the locks it took.
    private async ValueTask<T> InBudgetTransactionAsync<T>(
        DbTransaction? transaction, Func<OracleConnection, OracleTransaction, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            callerTransaction.Save("budget_write");
            (T Result, bool Wrote) enlisted;
            try
            {
                enlisted = await write(callerConnection, callerTransaction).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                callerTransaction.Rollback("budget_write");
                throw;
            }
            if (!enlisted.Wrote)
            {
                callerTransaction.Rollback("budget_write");
            }
            return enlisted.Result;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var (result, wrote) = await write(connection, ownTransaction).ConfigureAwait(false);
        if (wrote)
        {
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private static void AddBudgetKeys(OracleCommand command, IReadOnlyList<string> keys)
    {
        command.Parameters.Add(Int("keyCount", keys.Count));
        command.Parameters.Add(StrTable("keys", keys, NewBudget.MaxKeyLength));
    }

    private static long? NullableLong(OracleParameter parameter)
        => parameter.Value is OracleDecimal { IsNull: false } value ? value.ToInt64() : null;

    private static OracleParameter IntTable(string name, IReadOnlyList<int> values) => new(name, OracleDbType.Int32)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.ToArray(),
        Size = values.Count,
    };

    // Index-by tables whose elements may be null: a null element is bound as NULL.
    private static OracleParameter LongNTable(string name, IReadOnlyList<long?> values) => new(name, OracleDbType.Int64)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => (object?)value ?? DBNull.Value).ToArray(),
        Size = values.Count,
        ArrayBindStatus = [.. values.Select(value => value is null ? OracleParameterStatus.NullInsert : OracleParameterStatus.Success)],
    };

    private static OracleParameter RawNTable(string name, IReadOnlyList<Guid?> values) => new(name, OracleDbType.Raw)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => (object?)value?.ToByteArray() ?? DBNull.Value).ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => 16)],
        ArrayBindStatus = [.. values.Select(value => value is null ? OracleParameterStatus.NullInsert : OracleParameterStatus.Success)],
    };
}
