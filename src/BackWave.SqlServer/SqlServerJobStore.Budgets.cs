using System.Data;
using System.Data.Common;
using System.Text.Json;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// Every write of a budget locks the budget rows it touches one statement per row, in ascending ordinal key order,
// and then the reservation row. A budget key is visible ASCII in a varchar BIN2 column, so the ordinal sort in C# is
// the order of the database. A shared lock lets an UPDLOCK through, but SQL Server queues a new request behind a
// waiting one, so a lease write queued on a job row makes every later lock request on it wait too. So a holder of a
// budget row must not lock a job row after it: the reclaim reads the attempt without a lock, which is safe because a
// dead attempt never becomes live again, and a budget set locks the parents of its job before the budget row.
public sealed partial class SqlServerJobStore : IBudgetStore
{
    // The segment's workflows row, under a shared lock held to the commit: the dispatch transactions of a segment
    // share it, and the sweep's XLOCK, READPAST skips the segment while one is open. HOLDLOCK would lock the key range
    // of an absent row, and a caller that holds a budget row and then creates a workflow in that range would deadlock
    // with this reserve.
    private const string LockSegment =
        """
        DECLARE @bw_segment int;
        SELECT @bw_segment = 1 FROM backwave.workflows WITH (REPEATABLEREAD, ROWLOCK) WHERE workflow_id = @workflowId;
        """;

    // A statement that locks a set of rows locks them in no defined order, so each row is locked by a statement of
    // its own.
    private const string LockBudgetRows =
        """
        DECLARE @bw_keys TABLE (ordinal int PRIMARY KEY, budget_key varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL);
        INSERT INTO @bw_keys (ordinal, budget_key) SELECT CAST([key] AS int), [value] FROM OPENJSON(@keys);
        DECLARE @bw_k int = 0, @bw_kn int = (SELECT COUNT(*) FROM @bw_keys), @bw_key varchar(512), @bw_locked int;
        WHILE @bw_k < @bw_kn
        BEGIN
            SELECT @bw_key = budget_key FROM @bw_keys WHERE ordinal = @bw_k;
            SELECT @bw_locked = 1 FROM backwave.agent_budgets WITH (UPDLOCK, ROWLOCK) WHERE budget_key = @bw_key;
            SET @bw_k += 1;
        END;
        """;

    private const string LargestBigint = "9223372036854775807";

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

    // Under the budget rows' locks the reserve reads the lines with READCOMMITTEDLOCK: in a SNAPSHOT transaction a
    // plain read would miss the lines of a reserve that committed after the snapshot, while the UPDLOCK of a budget
    // row that only those lines changed does not fail. Every table is read by a seek: OPENJSON carries no
    // cardinality, and left to itself the optimizer scans the reservations, so a locking read would wait for the
    // uncommitted reservation of a reserve on any other budget.
    private static string BudgetRows(bool locking) =>
        $"""
        SELECT b.budget_key, b.mode, b.unit, b.limit_value, b.consumed, b.workflow_id,
               CAST(CASE WHEN x.reserved > {LargestBigint} THEN {LargestBigint} ELSE x.reserved END AS bigint)
        FROM OPENJSON(@keys) WITH (budget_key varchar(512) '$') k
        JOIN backwave.agent_budgets b {Seek(locking)} ON b.budget_key = k.budget_key COLLATE Latin1_General_100_BIN2
        CROSS APPLY (SELECT COALESCE(SUM(CAST(r.bound AS decimal(38, 0))), 0) AS reserved
                     FROM backwave.agent_budget_reservation_lines l {Seek(locking)}
                     JOIN backwave.agent_budget_reservations r {Seek(locking)} ON r.reservation_id = l.reservation_id
                     WHERE l.budget_key = b.budget_key AND l.reservation_state = 0) x
        """;

    private static string Seek(bool locking) => locking ? "WITH (READCOMMITTEDLOCK, FORCESEEK)" : "WITH (READCOMMITTED, FORCESEEK)";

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
            transaction, "budget_write",
            async (connection, ownOrCaller) =>
            {
                var result = await ReserveCoreAsync(connection, ownOrCaller, reservation, now, cancellationToken).ConfigureAwait(false);
                return (result, result is BudgetReserveResult.Reserved);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // The control epoch row comes before the segment's workflows row: a lift holds the epoch row and waits for its
    // control row, and a cancel mark while the control is active holds the control row and waits for the workflows
    // row, so a reserve that asked for the epoch while it held the workflows row would close a cycle with them.
    private async ValueTask<BudgetReserveResult> ReserveCoreAsync(
        SqlConnection connection, SqlTransaction transaction, BudgetReservation reservation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var live = await LockLiveAttemptAsync(
            connection, transaction, (reservation.Decision is null ? "" : EpochShareLock) + LockSegment,
            [new SqlParameter("workflowId", SqlDbType.UniqueIdentifier) { Value = reservation.WorkflowId }],
            reservation.JobId, reservation.Attempt, now, cancellationToken).ConfigureAwait(false);
        await FailpointAsync("budget-reserve", cancellationToken).ConfigureAwait(false);
        var exists = await LockReserveBudgetsAsync(connection, transaction, reservation, cancellationToken).ConfigureAwait(false);
        var budgets = (await ReadBudgetsAsync(
                connection, transaction, [.. reservation.Lines.Select(l => l.BudgetKey)], locking: true, cancellationToken)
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

    // An insert of a budget key by another transaction fails this one with 2627, and the next pass locks the row that
    // won.
    private async ValueTask<bool> LockReserveBudgetsAsync(
        SqlConnection connection, SqlTransaction transaction, BudgetReservation reservation, CancellationToken cancellationToken)
    {
        NewBudget[] lines = [.. reservation.Lines.OrderBy(l => l.BudgetKey, StringComparer.Ordinal)];
        await using var command = Cmd(
            $"""
            DECLARE @lines TABLE (
                ordinal int PRIMARY KEY, budget_key varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL, mode int NOT NULL,
                unit varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, limit_value bigint NULL, workflow_id uniqueidentifier NULL,
                creates bit NOT NULL);
            INSERT INTO @lines (ordinal, budget_key, mode, unit, limit_value, workflow_id, creates)
            SELECT CAST(j.[key] AS int), l.budget_key, l.mode, l.unit, l.limit_value, l.workflow_id, l.creates
            FROM OPENJSON(@terms) j
            CROSS APPLY OPENJSON(j.[value]) WITH (
                budget_key varchar(512) '$.Key', mode int '$.Mode', unit varchar(64) '$.Unit', limit_value bigint '$.Limit',
                workflow_id uniqueidentifier '$.Owner', creates bit '$.Creates') l;
            DECLARE @i int = 0, @n int = (SELECT COUNT(*) FROM @lines), @key varchar(512), @creates bit, @found int, @try int;
            WHILE @i < @n
            BEGIN
                SELECT @key = budget_key, @creates = creates FROM @lines WHERE ordinal = @i;
                SET @try = 1;
                WHILE 1 = 1
                BEGIN
                    SET @found = NULL;
                    SELECT @found = 1 FROM backwave.agent_budgets WITH (UPDLOCK, ROWLOCK) WHERE budget_key = @key;
                    IF @found = 1 OR @creates = 0 BREAK;
                    BEGIN TRY
                        INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                        SELECT budget_key, mode, unit, limit_value, 0, workflow_id FROM @lines WHERE ordinal = @i;
                        BREAK;
                    END TRY
                    BEGIN CATCH
                        IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                    END CATCH;
                    IF @try = {InsertOrLockTries} {InsertOrLockExhausted}
                    SET @try += 1;
                END;
                SET @i += 1;
            END;
            -- No key-range lock under SERIALIZABLE, which another reserve's insert would wait for; a reserve of the
            -- same id that commits first fails the insert with 2627.
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM backwave.agent_budget_reservations WITH (READCOMMITTED) WHERE reservation_id = @reservationId) THEN 1 ELSE 0 END;
            """,
            connection, transaction);
        // A line whose terms name another run's budget never creates it: that run has no budget.
        command.Parameters.Add("terms", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lines.Select(l => new
        {
            Key = l.BudgetKey,
            Mode = (int)l.Mode,
            l.Unit,
            l.Limit,
            Owner = l.WorkflowId,
            Creates = l.WorkflowId is not { } owner || owner == reservation.WorkflowId,
        }));
        command.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservation.ReservationId;
        try
        {
            return (int)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))! == 1;
        }
        catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
        {
            throw InsertOrLockGaveUp(exception);
        }
    }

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

    // A reserve of the same id that committed since the read under the locks fails the insert with 2627 and leaves
    // this one nothing to write. The foreign key of the lines is checked with locks also under READ_COMMITTED_SNAPSHOT,
    // and for rows from OPENJSON the optimizer checks it with a scan of the reservations, which waits for every
    // uncommitted reservation, so LOOP JOIN pins a seek of this reservation's row.
    private async ValueTask<bool> InsertReservationAsync(
        SqlConnection connection, SqlTransaction transaction, BudgetReservation reservation, string[] drawn,
        CancellationToken cancellationToken)
    {
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.agent_budget_reservations (reservation_id, workflow_id, job_id, attempt, bound, reservation_state)
            VALUES (@reservationId, @workflowId, @jobId, @attempt, @bound, 0)
            """,
            connection, transaction))
        {
            insert.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservation.ReservationId;
            insert.Parameters.Add("workflowId", SqlDbType.UniqueIdentifier).Value = reservation.WorkflowId;
            insert.Parameters.Add("jobId", SqlDbType.UniqueIdentifier).Value = reservation.JobId;
            insert.Parameters.Add("attempt", SqlDbType.Int).Value = reservation.Attempt;
            insert.Parameters.Add("bound", SqlDbType.BigInt).Value = (object?)reservation.Bound ?? DBNull.Value;
            try
            {
                await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException exception) when (IsDuplicate(exception))
            {
                return false;
            }
        }
        if (drawn.Length > 0)
        {
            await using var lines = Cmd(
                """
                INSERT INTO backwave.agent_budget_reservation_lines (reservation_id, budget_key, reservation_state)
                SELECT @reservationId, budget_key, 0 FROM OPENJSON(@keys) WITH (budget_key varchar(512) '$')
                OPTION (LOOP JOIN)
                """,
                connection, transaction);
            lines.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservation.ReservationId;
            lines.Parameters.Add(BudgetKeys(drawn));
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
            SELECT TOP (@max) r.reservation_id FROM backwave.agent_budget_reservations r WITH (READCOMMITTED)
            WHERE r.reservation_state = 0
              AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WITH (READCOMMITTED)
                              WHERE j.job_id = r.job_id AND j.state = 2 AND j.attempt = r.attempt AND j.lease_expiry > @leaseNow)
            ORDER BY r.[sequence]
            """,
            connection))
        {
            scan.Parameters.Add("leaseNow", SqlDbType.DateTimeOffset).Value = now;
            scan.Parameters.Add("max", SqlDbType.Int).Value = Math.Min(limit, options.Bounds.MaxPurgeBatch);
            await using var reader = await scan.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                dead.Add(reader.GetGuid(0));
            }
        }
        var reclaimed = 0;
        foreach (var reservationId in dead)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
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
        => InWriteTransactionAsync(
            transaction, "budget_write",
            async (connection, ownOrCaller) =>
            {
                var result = await CloseCoreAsync(connection, ownOrCaller, reservationId, close, actual, cancellationToken).ConfigureAwait(false);
                return (result, result == BudgetCloseResult.Closed);
            },
            cancellationToken);

    private async ValueTask<BudgetCloseResult> CloseCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid reservationId, ReservationClose close, long? actual,
        CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        // A reservation's lines never change after its reserve commits, so a read that holds no lock finds its keys.
        // Under REPEATABLE READ or SERIALIZABLE a plain read would hold its locks to the commit, and the holder of a
        // budget row this close waits for may itself close the reservation and update these lines.
        await using (var read = Cmd(
            "SELECT budget_key FROM backwave.agent_budget_reservation_lines WITH (READCOMMITTEDLOCK) WHERE reservation_id = @reservationId",
            connection, transaction))
        {
            read.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }
        }
        keys.Sort(StringComparer.Ordinal);

        ReservationState? state = null;
        long? bound = null;
        await using (var lockRows = Cmd(
            $"""
            {LockBudgetRows}
            SELECT reservation_state, bound FROM backwave.agent_budget_reservations WITH (UPDLOCK, ROWLOCK)
            WHERE reservation_id = @reservationId;
            """,
            connection, transaction))
        {
            lockRows.Parameters.Add(BudgetKeys(keys));
            lockRows.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
            await using var reader = await lockRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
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
            $"""
            UPDATE b SET consumed = CAST(CASE WHEN CAST(b.consumed AS decimal(38, 0)) + @charge > {LargestBigint} THEN {LargestBigint}
                                              ELSE CAST(b.consumed AS decimal(38, 0)) + @charge END AS bigint)
            FROM backwave.agent_budget_reservation_lines l WITH (READCOMMITTEDLOCK)
            JOIN backwave.agent_budgets b WITH (FORCESEEK) ON b.budget_key = l.budget_key
            WHERE l.reservation_id = @reservationId AND @charge <> 0 AND b.consumed <> {LargestBigint};
            UPDATE backwave.agent_budget_reservations SET reservation_state = @state WHERE reservation_id = @reservationId;
            UPDATE backwave.agent_budget_reservation_lines WITH (READCOMMITTEDLOCK) SET reservation_state = @state
            WHERE reservation_id = @reservationId;
            """,
            connection, transaction);
        write.Parameters.Add("charge", SqlDbType.BigInt).Value = charge;
        write.Parameters.Add("reservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
        write.Parameters.Add("state", SqlDbType.Int).Value = (int)to;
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
            (connection, ownOrCaller) => SetBudgetCoreAsync(connection, ownOrCaller, budget, job?.Parents ?? [], cancellationToken),
            cancellationToken,
            budget.WorkflowId is { } workflowId ? InboxTake(RunOf("@workflowId"), "workflowId", workflowId, cancellationToken) : null)
            .ConfigureAwait(false);
    }

    // A run-scoped budget lands on the run's current segment, read under the run's inbox row, so a continuation
    // either moves it or commits before it.
    private async ValueTask<(BudgetSetResult Result, bool Keep)> SetBudgetCoreAsync(
        SqlConnection connection, SqlTransaction transaction, NewBudget budget, IReadOnlyList<Guid> parents,
        CancellationToken cancellationToken)
    {
        if (budget.WorkflowId is { } workflowId)
        {
            await using var current = Cmd(
                $"""
                DECLARE @segment uniqueidentifier;
                {CurrentSegment("@workflowId", "@segment")}
                SELECT w.workflow_id FROM backwave.workflows w WITH (REPEATABLEREAD, ROWLOCK) WHERE w.workflow_id = @segment;
                """,
                connection, transaction);
            current.Parameters.Add("workflowId", SqlDbType.UniqueIdentifier).Value = workflowId;
            if (await current.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not Guid segment)
            {
                return (BudgetSetResult.NotFound, false);
            }
            budget = budget with { WorkflowId = segment };
        }
        var sortedParents = parents.Distinct().ToArray();
        Array.Sort(sortedParents);
        foreach (var parentId in sortedParents)
        {
            await using var parent = Cmd("SELECT state FROM backwave.jobs WITH (UPDLOCK, ROWLOCK) WHERE job_id = @id", connection, transaction);
            parent.Parameters.Add("id", SqlDbType.UniqueIdentifier).Value = parentId;
            await parent.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        bool created;
        NewBudget existing;
        await using (var upsert = Cmd(
            $"""
            DECLARE @created int = 0, @found int, @try int = 1, @mode int, @unit varchar(64), @limit bigint, @owner uniqueidentifier;
            WHILE 1 = 1
            BEGIN
                SET @found = NULL;
                SELECT @found = 1, @mode = mode, @unit = unit, @limit = limit_value, @owner = workflow_id
                FROM backwave.agent_budgets WITH (UPDLOCK, ROWLOCK) WHERE budget_key = @key;
                IF @found = 1 BREAK;
                BEGIN TRY
                    INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                    VALUES (@key, @newMode, @newUnit, @newLimit, 0, @newOwner);
                    SELECT @created = 1, @mode = @newMode, @unit = @newUnit, @limit = @newLimit, @owner = @newOwner;
                    BREAK;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                END CATCH;
                IF @try = {InsertOrLockTries} {InsertOrLockExhausted}
                SET @try += 1;
            END;
            SELECT @created, @mode, @unit, @limit, @owner;
            """,
            connection, transaction))
        {
            upsert.Parameters.Add(BudgetKey(budget.BudgetKey));
            upsert.Parameters.Add("newMode", SqlDbType.Int).Value = (int)budget.Mode;
            upsert.Parameters.Add("newUnit", SqlDbType.VarChar, NewBudget.MaxUnitLength).Value = budget.Unit;
            upsert.Parameters.Add("newLimit", SqlDbType.BigInt).Value = (object?)budget.Limit ?? DBNull.Value;
            upsert.Parameters.Add("newOwner", SqlDbType.UniqueIdentifier).Value = (object?)budget.WorkflowId ?? DBNull.Value;
            try
            {
                await using var reader = await upsert.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
                created = reader.GetInt32(0) == 1;
                existing = new NewBudget
                {
                    BudgetKey = budget.BudgetKey,
                    Mode = (BudgetMode)reader.GetInt32(1),
                    Unit = reader.GetString(2),
                    Limit = reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    WorkflowId = reader.IsDBNull(4) ? null : reader.GetGuid(4),
                };
            }
            catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
            {
                throw InsertOrLockGaveUp(exception);
            }
        }
        var result = created ? BudgetSetResult.Created : Setting(budget, existing);
        if (result == BudgetSetResult.Changed)
        {
            await using var change = Cmd(
                "UPDATE backwave.agent_budgets SET mode = @newMode, limit_value = @newLimit WHERE budget_key = @key", connection, transaction);
            change.Parameters.Add("newMode", SqlDbType.Int).Value = (int)budget.Mode;
            change.Parameters.Add("newLimit", SqlDbType.BigInt).Value = (object?)budget.Limit ?? DBNull.Value;
            change.Parameters.Add(BudgetKey(budget.BudgetKey));
            await change.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return (result, result is BudgetSetResult.Created or BudgetSetResult.Changed);
    }

    private static BudgetSetResult Setting(NewBudget terms, NewBudget existing)
        => existing.Unit != terms.Unit || existing.WorkflowId != terms.WorkflowId ? BudgetSetResult.Conflict
            : existing == terms ? BudgetSetResult.Unchanged
            : BudgetSetResult.Changed;

    private async ValueTask CreateRunBudgetsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, NewBudget[] owned, CancellationToken cancellationToken)
    {
        NewBudget[] sorted = [.. owned.OrderBy(b => b.BudgetKey, StringComparer.Ordinal)];
        await using var command = Cmd(
            """
            DECLARE @owned TABLE (
                ordinal int PRIMARY KEY, budget_key varchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL, mode int NOT NULL,
                unit varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, limit_value bigint NULL);
            INSERT INTO @owned (ordinal, budget_key, mode, unit, limit_value)
            SELECT CAST(j.[key] AS int), b.budget_key, b.mode, b.unit, b.limit_value
            FROM OPENJSON(@budgets) j
            CROSS APPLY OPENJSON(j.[value]) WITH (
                budget_key varchar(512) '$.Key', mode int '$.Mode', unit varchar(64) '$.Unit', limit_value bigint '$.Limit') b;
            DECLARE @i int = 0, @n int = (SELECT COUNT(*) FROM @owned);
            WHILE @i < @n
            BEGIN
                BEGIN TRY
                    INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                    SELECT budget_key, mode, unit, limit_value, 0, @workflowId FROM @owned WHERE ordinal = @i;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                    UPDATE b SET mode = o.mode, limit_value = o.limit_value
                    FROM @owned o JOIN backwave.agent_budgets b ON b.budget_key = o.budget_key
                    WHERE o.ordinal = @i AND b.workflow_id = @workflowId AND b.unit = o.unit;
                END CATCH;
                SET @i += 1;
            END;
            """,
            connection, transaction);
        command.Parameters.Add("budgets", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(sorted.Select(b => new { Key = b.BudgetKey, Mode = (int)b.Mode, b.Unit, b.Limit }));
        command.Parameters.Add("workflowId", SqlDbType.UniqueIdentifier).Value = workflowId;
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(
        IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budgetKeys);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        // The keys bind as varchar, which would turn a key no budget can have into another budget's key.
        string[] keys = [.. budgetKeys.Where(CanBeBudgetKey).Distinct(StringComparer.Ordinal)];
        if (keys.Length == 0)
        {
            return [];
        }
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadBudgetsAsync(connection, null, keys, locking: false, cancellationToken).ConfigureAwait(false);
    }

    private static bool CanBeBudgetKey(string key)
        => key is { Length: > 0 and <= NewBudget.MaxKeyLength } && key.All(c => c is >= '!' and <= '~');

    // Read by one statement, so the budgets come from one snapshot however many keys there are.
    private async ValueTask<List<BudgetRow>> ReadBudgetsAsync(
        SqlConnection connection, SqlTransaction? transaction, IReadOnlyList<string> keys, bool locking,
        CancellationToken cancellationToken)
    {
        var rows = new List<BudgetRow>();
        await using var command = Cmd(BudgetRows(locking), connection, transaction);
        command.Parameters.Add(BudgetKeys(keys));
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new BudgetRow
            {
                BudgetKey = reader.GetString(0),
                Mode = (BudgetMode)reader.GetInt32(1),
                Unit = reader.GetString(2),
                Limit = reader.IsDBNull(3) ? null : reader.GetInt64(3),
                Consumed = reader.GetInt64(4),
                WorkflowId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
                Reserved = reader.GetInt64(6),
            });
        }
        rows.Sort(static (a, b) => string.CompareOrdinal(a.BudgetKey, b.BudgetKey));
        return rows;
    }

    // The ids with no workflows row and no job that still own a run budget or a closed reservation: segments an older
    // node deleted, and jobs outside any workflow that are gone. Such an id with only Reserved reservations waits for
    // the reclaim, which closes them.
    private async ValueTask<List<Guid>> FindOrphanedBudgetOwnersAsync(
        SqlConnection connection, SqlTransaction transaction, List<Guid> owners, CancellationToken cancellationToken)
    {
        var orphaned = new List<Guid>();
        foreach (var slice in owners.Chunk(MaxIdsPerCommand))
        {
            var ids = ParameterList("o", slice.Length);
            await using var find = Cmd(
                $"""
                SELECT b.workflow_id FROM backwave.agent_budgets b
                WHERE b.workflow_id IN ({ids})
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = b.workflow_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = b.workflow_id)
                UNION
                SELECT r.workflow_id FROM backwave.agent_budget_reservations r
                WHERE r.workflow_id IN ({ids}) AND r.reservation_state <> 0
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = r.workflow_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = r.workflow_id)
                """,
                connection, transaction);
            AddIdList(find, "o", slice);
            await using var reader = await find.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                orphaned.Add(reader.GetGuid(0));
            }
        }
        return orphaned;
    }

    // The lines are deleted here, not by a cascade, which would take them before the budget rows. Every key of every
    // segment is locked before any reservation row, so a batch of several slices keeps the one key order.
    private async Task PurgeSegmentBudgetsAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<Guid> segments, CancellationToken cancellationToken)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var slice in segments.Chunk(MaxIdsPerCommand))
        {
            var ids = ParameterList("w", slice.Length);
            await using var read = Cmd(
                $"""
                SELECT budget_key FROM backwave.agent_budgets WHERE workflow_id IN ({ids})
                UNION
                SELECT l.budget_key FROM backwave.agent_budget_reservations r
                JOIN backwave.agent_budget_reservation_lines l ON l.reservation_id = r.reservation_id
                WHERE r.workflow_id IN ({ids}) AND r.reservation_state = 0
                """,
                connection, transaction);
            AddIdList(read, "w", slice);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }
        }
        if (keys.Count > 0)
        {
            await using var lockKeys = Cmd(LockBudgetRows, connection, transaction);
            lockKeys.Parameters.Add(BudgetKeys(keys));
            await lockKeys.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var slice in segments.Chunk(MaxIdsPerCommand))
        {
            var ids = ParameterList("w", slice.Length);
            await using var purge = Cmd(
                $"""
                DECLARE @locked int;
                SELECT @locked = COUNT(r.reservation_state)
                FROM backwave.agent_budget_reservations r WITH (UPDLOCK, ROWLOCK, FORCESEEK) WHERE r.workflow_id IN ({ids});
                UPDATE b SET consumed = CAST(CASE WHEN CAST(b.consumed AS decimal(38, 0)) + c.charge > {LargestBigint} THEN {LargestBigint}
                                                  ELSE CAST(b.consumed AS decimal(38, 0)) + c.charge END AS bigint)
                FROM (SELECT l.budget_key, SUM(CAST(r.bound AS decimal(38, 0))) AS charge
                      FROM backwave.agent_budget_reservations r
                      JOIN backwave.agent_budget_reservation_lines l ON l.reservation_id = r.reservation_id
                      WHERE r.workflow_id IN ({ids}) AND r.reservation_state = 0 AND r.bound > 0
                      GROUP BY l.budget_key) c
                JOIN backwave.agent_budgets b WITH (FORCESEEK) ON b.budget_key = c.budget_key
                WHERE b.consumed <> {LargestBigint};
                DELETE b FROM backwave.agent_budgets b WITH (FORCESEEK) WHERE b.workflow_id IN ({ids});
                DELETE l FROM backwave.agent_budget_reservations r
                JOIN backwave.agent_budget_reservation_lines l WITH (FORCESEEK) ON l.reservation_id = r.reservation_id
                WHERE r.workflow_id IN ({ids});
                DELETE r FROM backwave.agent_budget_reservations r WITH (FORCESEEK) WHERE r.workflow_id IN ({ids});
                """,
                connection, transaction);
            AddIdList(purge, "w", slice);
            await purge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // A key is bound as varchar, the column's type: an nvarchar parameter would convert the column and scan.
    private static SqlParameter BudgetKey(string key) => new("key", SqlDbType.VarChar, NewBudget.MaxKeyLength) { Value = key };

    // A list of keys travels as one JSON array, so no list is limited by the 2,100 parameters of a command.
    private static SqlParameter BudgetKeys(IEnumerable<string> keys)
        => new("keys", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(keys) };
}
