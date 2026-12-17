using System.Data;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using static BackWave.SqlServer.Tests.SqlServerSignalInboxTests;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The SQL Server budgets beyond the Conformance clauses, against writers on other connections: a reserve reads what
/// is reserved under the budget's lock, reservations on many connections keep every Hard limit without a deadlock, and
/// the reclaim reads a reservation's state again under the locks, so a settle that closed it first is charged once.
/// The dispatch transaction holds the control epoch, its segment row, and the slot's job row in shared locks to its
/// commit, the epoch first, and a budget set locks its job's parents before the budget row.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerBudgetTests
{
    private const int SnapshotUpdateConflict = 3960;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // Longer than any call here takes when it does not wait on a lock. The server may run under emulation.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReserve_WaitsForAnOpenReserveOnItsBudget_AndCountsItsBound(bool commit)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("held", limit: 10);
        var (holder, waiter) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(holder, 6, budget), T0, transaction));

        var other = Task.Run(async () => await store.ReserveAsync(Reservation(waiter, 6, budget), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, other);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal<BudgetReserveResult>(
            commit ? new BudgetReserveResult.Denied(budget.BudgetKey, BudgetDenial.Exhausted) : new BudgetReserveResult.Reserved(),
            await other.WaitAsync(NoWait));
        Assert.Equal(6L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
    }

    [Fact]
    public async Task ReservationsOnManyConnections_KeepEveryHardLimit_AndNeverDeadlock()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (narrow, wide) = (Hard("race-narrow", limit: 30), Hard("race-wide", limit: 40));
        var racers = new List<BudgetReservation>();
        for (var i = 0; i < 48; i++)
        {
            var slot = await LeaseSlotAsync(store);
            racers.Add(Reservation(slot, 1 + i % 3, i % 2 == 0 ? [narrow, wide] : [wide, narrow]));
        }
        var settled = Reservation(await LeaseSlotAsync(store), 4, narrow, wide);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(settled, T0));

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reserves = racers.Select(r => Task.Run(async () =>
        {
            await start.Task;
            return await store.ReserveAsync(r, T0);
        })).ToList();
        var settle = Task.Run(async () =>
        {
            await start.Task;
            return await store.SettleAsync(settled.ReservationId, 4);
        });
        start.SetResult();
        var results = await Task.WhenAll(reserves);
        Assert.Equal(BudgetCloseResult.Closed, await settle);

        var reserved = racers.Where((_, i) => results[i] is BudgetReserveResult.Reserved).Sum(r => r.Bound!.Value);
        var rows = (await store.GetBudgetsAsync([narrow.BudgetKey, wide.BudgetKey])).ToDictionary(r => r.BudgetKey);
        foreach (var budget in new[] { narrow, wide })
        {
            var row = rows[budget.BudgetKey];
            Assert.Equal((4L, reserved), (row.Consumed, row.Reserved));
            Assert.True(row.Consumed + row.Reserved <= budget.Limit, $"{budget.BudgetKey}: {row.Consumed} + {row.Reserved} passes {budget.Limit}.");
        }
        for (var i = 0; i < racers.Count; i++)
        {
            if (results[i] is BudgetReserveResult.Denied denied)
            {
                var row = rows[denied.BudgetKey];
                Assert.True(racers[i].Bound > row.Limit - row.Consumed - row.Reserved, $"A bound of {racers[i].Bound} was denied on {denied.BudgetKey} with room for it.");
            }
            else
            {
                Assert.IsType<BudgetReserveResult.Reserved>(results[i]);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheReclaim_WaitsForAnOpenSettle_AndChargesTheReservationOnce(bool commit)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("reclaim-shared", limit: 100);
        var reservation = Reservation(await LeaseSlotAsync(store), 10, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 4, transaction));

        var reclaim = Task.Run(async () => await store.ReclaimAsync(T0 + Lease, 32));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, reclaim);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await reclaim.WaitAsync(NoWait));
        var row = Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal((commit ? 4L : 10L, 0L), (row.Consumed, row.Reserved));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSweep_WaitsForAnOpenSettleOfItsSegment_AndChargesTheReservationOnce(bool commit)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = Guid.NewGuid();
        var slot = await LeaseRunSlotAsync(store, run);
        var (runBudget, shared) = (Hard($"run:{run:N}", limit: 50, workflowId: run), Hard("sweep-shared", limit: 100));
        var reservation = Reservation(slot, 10, runBudget, shared);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 4, transaction));

        var purge = Task.Run(async () => await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 500));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, purge);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(1, await purge.WaitAsync(NoWait));
        Assert.Null(await store.GetWorkflowAsync(run));
        var row = Assert.Single(await store.GetBudgetsAsync([runBudget.BudgetKey, shared.BudgetKey]));
        Assert.Equal((shared.BudgetKey, commit ? 4L : 10L, 0L), (row.BudgetKey, row.Consumed, row.Reserved));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservation.ReservationId, 1));
    }

    // An open reserve holds its segment's workflows row in a shared lock, so the sweep's XLOCK skips the segment and
    // never reaches the budget rows the reserve holds. The slot here is a job outside the segment, so the segment
    // drains while the reserve is open. After the commit the next sweep deletes the segment and charges the
    // reservation at its bound, once.
    [Fact]
    public async Task TheSweep_SkipsASegmentUnderAnOpenReserve_WithoutWaiting_AndChargesItsReservationOnceAfterTheCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var segment = Guid.NewGuid();
        var member = await LeaseRunSlotAsync(store, segment);
        var (runBudget, shared) = (Hard($"run:{segment:N}", limit: 50, workflowId: segment), Hard("open-shared", limit: 100));
        foreach (var budget in new[] { runBudget, shared })
        {
            Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        }
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        var reservation = Reservation(await LeaseSlotAsync(store), 10, runBudget, shared) with { WorkflowId = segment };
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0, transaction));

        Assert.Equal(1, await SqlServerLockWaits.WithoutWaitingOnAsync(
            connection, store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10).AsTask()));
        Assert.NotNull(await store.GetWorkflowAsync(segment));
        await transaction.CommitAsync();

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(segment));
        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Equal(0, await store.ReclaimAsync(T0 + Lease, 32));
        var row = Assert.Single(await store.GetBudgetsAsync([runBudget.BudgetKey, shared.BudgetKey]));
        Assert.Equal((shared.BudgetKey, 10L, 0L), (row.BudgetKey, row.Consumed, row.Reserved));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservation.ReservationId, 1));
    }

    // A job outside any workflow reserves under its own id, which names no workflows row, so the sweep must not take
    // its budgets and reservations for those of a purged segment while the job lives.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSweep_KeepsTheBudgetsAndReservationsOfALiveJobOutsideAnyWorkflow(bool ownBudget)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        var budget = Hard($"standalone-{ownBudget}", limit: 100, workflowId: ownBudget ? slot.JobId : null);
        var (settled, open) = (Reservation(slot, 10, budget), Reservation(slot, 10, budget));
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(settled, T0));
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(settled.ReservationId, 3));
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(open, T0));

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10);

        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(open.ReservationId, 4));
        Assert.IsType<BudgetReserveResult.AlreadyReserved>(await store.ReserveAsync(settled, T0));
        Assert.Equal(7L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Consumed);
    }

    // The attempt-live read of a reserve holds to its commit, so an attempt that ends while a reserve is open ends
    // after it, and the reclaim then charges the reservation.
    [Fact]
    public async Task AnOpenReserve_HoldsItsSlotsJobRow_SoTheSlotsOutcomeWaitsForItsCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("live", limit: 100);
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(slot, 10, budget), T0, transaction));

        var outcome = Task.Run(async () => await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, outcome);
        await transaction.CommitAsync();

        Assert.Equal(OutcomeResult.Applied, await outcome.WaitAsync(NoWait));
        Assert.Equal(1, await store.ReclaimAsync(T0, 32));
        var row = Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal((10L, 0L), (row.Consumed, row.Reserved));
    }

    // A lift holds the epoch row and waits for its control row, and a cancel mark while the control is active holds
    // the control row and waits for the segment row. A reserve that funds a decision takes the epoch before the
    // segment row, so it never holds the segment row while it waits for the epoch, and all three finish. The reserve
    // pauses after its first locks, so the mark and the lift queue behind it before it goes on.
    [Fact]
    public async Task AFundedReserve_TakesTheEpochBeforeTheSegmentRow_SoAMarkAndALiftInFlightDoNotDeadlockWithIt()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (paused, resume) = (NewSignal(), NewSignal());
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "budget-reserve" && paused.TrySetResult())
                {
                    await resume.Task;
                }
            },
        });
        var control = await ApplyCancelControlAsync(store);
        var segment = Guid.NewGuid();
        var funded = await FundedReservationAsync(store, segment);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var reserve = Task.Run(async () => await store.ReserveAsync(funded, T0, transaction));
        await paused.Task.WaitAsync(NoWait);
        var mark = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(control.ControlId, segment, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, mark);
        var lift = Task.Run(async () => await store.LiftControlAsync(control.ControlId, "bob", null, T0));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, mark, lift);
        resume.SetResult();

        var reserved = await reserve.WaitAsync(NoWait);
        await transaction.CommitAsync();
        var (marked, lifted) = (await mark.WaitAsync(NoWait), await lift.WaitAsync(NoWait));
        Assert.IsType<BudgetReserveResult.Reserved>(reserved);
        Assert.Equal((ControlCancelResult.Cancelled, ControlLiftResult.Lifted), (marked, lifted));
    }

    // AFundedReserve_TakesTheEpochBeforeTheSegmentRow_SoAMarkAndALiftInFlightDoNotDeadlockWithIt can only catch an
    // epoch lock that comes after its pause. While a lift holds the epoch, a funded reserve waits for it before it
    // locks the segment row, so the segment row stays free.
    [Fact]
    public async Task AFundedReserve_ThatWaitsForTheEpoch_HoldsNoSegmentRow()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var control = await ApplyCancelControlAsync(store);
        var segment = Guid.NewGuid();
        var funded = await FundedReservationAsync(store, segment);
        await using var lifting = await SqlServerTestDatabase.OpenAsync();
        await using var lift = (SqlTransaction)await lifting.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "bob", null, T0, lift));

        var reserve = Task.Run(async () => await store.ReserveAsync(funded, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(lifting, reserve);
        await using (var probe = await SqlServerTestDatabase.OpenAsync())
        {
            await using var probing = (SqlTransaction)await probe.BeginTransactionAsync();
            Assert.Equal(1, await LockNowaitAsync(
                probe, probing, "SELECT workflow_id FROM backwave.workflows WITH (XLOCK, ROWLOCK) WHERE workflow_id = @id", segment));
            await probing.RollbackAsync();
        }
        await lift.CommitAsync();

        Assert.IsType<BudgetReserveResult.EpochMoved>(await reserve.WaitAsync(NoWait));
    }

    [Fact]
    public async Task ARunStart_SetsTheTermsOfABudgetItsRunAlreadyOwns_AndLeavesABudgetItDoesNotOwn()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = Guid.NewGuid();
        var (owned, otherOwner, otherUnit) = (Hard($"run:{run:N}", 10, run), Hard("start-other-owner", 10, Guid.NewGuid()), Hard("start-other-unit", 10, run));
        await using (var connection = await SqlServerTestDatabase.OpenAsync())
        {
            await using var seed = new SqlCommand(
                """
                INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                VALUES (@owned, 0, 'tokens', 10, 3, @run), (@otherOwner, 0, 'tokens', 10, 3, @other), (@otherUnit, 0, 'calls', 10, 3, @run)
                """,
                connection);
            seed.Parameters.AddWithValue("owned", owned.BudgetKey);
            seed.Parameters.AddWithValue("otherOwner", otherOwner.BudgetKey);
            seed.Parameters.AddWithValue("otherUnit", otherUnit.BudgetKey);
            seed.Parameters.AddWithValue("run", run);
            seed.Parameters.AddWithValue("other", otherOwner.WorkflowId!.Value);
            await seed.ExecuteNonQueryAsync();
        }
        NewBudget Soft(NewBudget budget) => budget with { Mode = BudgetMode.Soft, Limit = 20, WorkflowId = run };

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [Job("budget-start")] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [], [Soft(owned), Soft(otherOwner), Soft(otherUnit)]));

        var rows = (await store.GetBudgetsAsync([owned.BudgetKey, otherOwner.BudgetKey, otherUnit.BudgetKey]))
            .ToDictionary(b => b.BudgetKey, b => (b.Mode, b.Limit, b.Consumed));
        Assert.Equal((BudgetMode.Soft, (long?)20, 3L), rows[owned.BudgetKey]);
        Assert.Equal((BudgetMode.Hard, (long?)10, 3L), rows[otherOwner.BudgetKey]);
        Assert.Equal((BudgetMode.Hard, (long?)10, 3L), rows[otherUnit.BudgetKey]);
    }

    // In a SNAPSHOT transaction a budget row that another transaction commits after the snapshot is not there for the
    // set's lock and still fails its insert. The set fails instead of trying again forever: with 3960 when SQL Server
    // refuses the locking read of the newer row, or with the store's error when its tries run out.
    [Fact]
    public async Task ABudgetSet_InASnapshotTransaction_FailsOnARowCommittedAfterItsSnapshot_InsteadOfSpinning()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var budget = Hard("late", limit: 10);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using (var snapshot = new SqlCommand("SELECT COUNT(*) FROM backwave.agent_budgets", connection, transaction))
        {
            await snapshot.ExecuteScalarAsync();
        }
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));

        var error = await Record.ExceptionAsync(
            async () => await store.SetBudgetAsync(budget with { Limit = 20 }, null, T0, transaction).AsTask().WaitAsync(NoWait));
        Assert.True(
            error is SqlException { Number: SnapshotUpdateConflict } or InvalidOperationException,
            $"The set failed with {error?.GetType().Name ?? "nothing"}: {error?.Message}");
    }

    // A reserve holds its slot's job row in a shared lock while it waits for a budget row, and a heartbeat of the slot
    // asks for that row to write it. A budget set whose job waits on the slot locks the slot's row before the budget
    // row. Had it taken the budget row first, its lock on the slot's row would wait behind the heartbeat, the
    // heartbeat behind the reserve, and the reserve behind the set.
    [Fact]
    public async Task ABudgetSetWithAJobThatWaitsOnASlot_LocksTheSlotBeforeTheBudget_SoAQueuedHeartbeatClosesNoCycle()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("parented", limit: 100);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var slot = await LeaseSlotAsync(store);
        await using var budgetHolder = await SqlServerTestDatabase.OpenAsync();
        await using var heldBudget = (SqlTransaction)await budgetHolder.BeginTransactionAsync();
        await using (var lockBudget = new SqlCommand(
            "SELECT 1 FROM backwave.agent_budgets WITH (UPDLOCK, ROWLOCK) WHERE budget_key = @budgetKey", budgetHolder, heldBudget))
        {
            lockBudget.Parameters.Add("budgetKey", SqlDbType.VarChar, NewBudget.MaxKeyLength).Value = budget.BudgetKey;
            Assert.Equal(1, await lockBudget.ExecuteScalarAsync());
        }
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        Task<BudgetSetResult> set;
        Task<BudgetReserveResult> reserve;
        Task<IReadOnlyList<HeartbeatResult>> heartbeat;
        try
        {
            var child = Job($"budget-{Guid.NewGuid():N}") with { Parents = [slot.JobId] };
            set = Task.Run(async () => await store.SetBudgetAsync(budget with { Limit = 200 }, child, T0));
            await SqlServerLockWaits.UntilBlockedByAsync(budgetHolder, set);
            reserve = Task.Run(async () => await store.ReserveAsync(Reservation(slot, 10, budget), T0, transaction));
            await SqlServerLockWaits.UntilQueuedBehindAsync(budgetHolder, set, reserve);
            heartbeat = Task.Run(async () => await store.HeartbeatAsync("w1", [slot.JobId], Lease, T0));
            await SqlServerLockWaits.UntilQueuedBehindAsync(budgetHolder, set, reserve, heartbeat);
        }
        finally
        {
            await heldBudget.RollbackAsync();
        }

        Assert.Equal(BudgetSetResult.Changed, await set.WaitAsync(NoWait));
        Assert.IsType<BudgetReserveResult.Reserved>(await reserve.WaitAsync(NoWait));
        await transaction.CommitAsync();
        Assert.True(Assert.Single(await heartbeat.WaitAsync(NoWait)).Renewed);
    }

    internal static async Task<NewControl> ApplyCancelControlAsync(SqlServerJobStore store)
    {
        var control = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Attribute,
            ScopeKey = "tenant",
            ScopeValue = "acme",
            Verb = ControlVerb.Cancel,
            Actor = "alice",
            Reason = "incident",
        };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0));
        return control;
    }

    // A reservation of a leased member of the segment that funds its Allow decision at the current control epoch.
    internal static async Task<BudgetReservation> FundedReservationAsync(SqlServerJobStore store, Guid segment)
    {
        var slot = await LeaseRunSlotAsync(store, segment);
        return Reservation(slot, 10, Hard("funded", limit: 100)) with
        {
            Decision = new GovernanceRecord
            {
                RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
                Kind = GovernanceRecordKind.EffectDecision,
                RunId = segment,
                ExecutionId = slot.JobId,
                Attempt = slot.Attempt,
                ActionId = slot.JobId,
                Decision = GovernanceDecision.Allow,
                ControlEpoch = await store.ReadControlEpochAsync(),
            },
        };
    }

    internal static async Task AllowSnapshotIsolationAsync()
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var command = new SqlCommand(
            """
            IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) = 0
                ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    internal static NewBudget Hard(string key, long limit, Guid? workflowId = null)
        => new() { BudgetKey = key, Mode = BudgetMode.Hard, Unit = "tokens", Limit = limit, WorkflowId = workflowId };

    internal static BudgetReservation Reservation(JobRecord slot, long bound, params NewBudget[] lines) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = slot.WorkflowId ?? slot.JobId,
        JobId = slot.JobId,
        Attempt = slot.Attempt,
        Bound = bound,
        Lines = lines,
    };

    internal static async Task<JobRecord> LeaseSlotAsync(SqlServerJobStore store)
    {
        var job = Job($"budget-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, Lease, T0)));
    }

    internal static async Task<JobRecord> LeaseRunSlotAsync(SqlServerJobStore store, Guid run)
    {
        var member = Job($"budget-{run:N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = run, Members = [member] }, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [member.Queue], 1, Lease, T0)));
    }

    internal static NewJob Job(string queue) => new(Guid.NewGuid(), "budget-probe", "{}"u8.ToArray(), queue, T0);

    internal static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
