using System.Data;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using static BackWave.SqlServer.Tests.SqlServerSignalInboxTests;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerBudgetTests
{
    private const int SnapshotUpdateConflict = 3960;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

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
    // set's lock and still fails its insert. The set fails with 3960 when SQL Server refuses the locking read of the
    // newer row, or with the store's error when its tries run out.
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

    [Fact]
    public async Task TwoReservesThatNameTheirBudgetsInOppositeOrders_LockThemInKeyOrder_AndNeitherDeadlocks()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (a, b) = (Hard("order-a", limit: 100), Hard("order-b", limit: 100));
        foreach (var budget in new[] { a, b })
        {
            Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        }
        var (holder, forward, backward) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(holder, 10, a, b), T0, transaction));

        var first = Task.Run(async () => await store.ReserveAsync(Reservation(forward, 10, a, b), T0));
        var second = Task.Run(async () => await store.ReserveAsync(Reservation(backward, 10, b, a), T0));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, first, second);
        await transaction.RollbackAsync();

        Assert.IsType<BudgetReserveResult.Reserved>(await first.WaitAsync(NoWait));
        Assert.IsType<BudgetReserveResult.Reserved>(await second.WaitAsync(NoWait));
        Assert.All(await store.GetBudgetsAsync([a.BudgetKey, b.BudgetKey]), row => Assert.Equal(20L, row.Reserved));
    }

    [Fact]
    public async Task AReserve_DoesNotWaitForAnOpenReserveOnAnotherBudget()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (open, other) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(open, 10, Hard("open", limit: 100)), T0, transaction));

        Assert.IsType<BudgetReserveResult.Reserved>(await SqlServerLockWaits.WithoutWaitingOnAsync(
            connection, store.ReserveAsync(Reservation(other, 10, Hard("other", limit: 100)), T0).AsTask()));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AReserve_TakesItsSegmentRowBeforeItsBudgetRows_SoTheSweepOfTheSegmentClosesNoCycleWithIt()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (paused, resume) = (NewSignal(), NewSignal());
        var pausing = PausingAt("budget-reserve", paused, resume);
        var segment = Guid.NewGuid();
        var member = await LeaseRunSlotAsync(store, segment);
        var runBudget = Hard($"run:{segment:N}", limit: 50, workflowId: segment);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(runBudget, null, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        var reservation = Reservation(await LeaseSlotAsync(store), 10, runBudget) with { WorkflowId = segment };
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await VolunteerAsDeadlockVictimAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var reserve = Task.Run(async () => await pausing.ReserveAsync(reservation, T0, transaction));
        await paused.Task.WaitAsync(NoWait);
        var sweep = Task.Run(async () => await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        await SqlServerLockWaits.UntilDoneOrBlockedByAsync(connection, sweep);
        resume.SetResult();

        Assert.IsType<BudgetReserveResult.Reserved>(await reserve.WaitAsync(NoWait));
        await transaction.CommitAsync();
        Assert.Equal(1, await sweep.WaitAsync(NoWait));
        Assert.NotNull(await store.GetWorkflowAsync(segment));
    }

    [Fact]
    public async Task TheReclaimOfAnEndedAttempt_NeverLocksItsJobRow_SoAReserveOfTheNextAttemptAndAQueuedHeartbeatCloseNoCycle()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (paused, resume) = (NewSignal(), NewSignal());
        var pausing = PausingAt("budget-reserve", paused, resume);
        var budget = Hard("retried", limit: 100);
        var first = await LeaseSlotAsync(store);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(first, 10, budget), T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(first.JobId, "w1", first.Attempt, new JobOutcome.Failure(T0, "retry"), T0));
        var second = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [first.Queue], 1, Lease, T0)));
        Assert.Equal(first.Attempt + 1, second.Attempt);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await VolunteerAsDeadlockVictimAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var reserve = Task.Run(async () => await pausing.ReserveAsync(Reservation(second, 10, budget), T0, transaction));
        await paused.Task.WaitAsync(NoWait);
        var heartbeat = Task.Run(async () => await store.HeartbeatAsync("w1", [second.JobId], Lease, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, heartbeat);
        var reclaim = Task.Run(async () => await store.ReclaimAsync(T0, 32));
        await SqlServerLockWaits.UntilDoneOrWaitingOnALockAsync(reclaim, others: 1);
        resume.SetResult();

        Assert.IsType<BudgetReserveResult.Reserved>(await reserve.WaitAsync(NoWait));
        await transaction.CommitAsync();
        Assert.Equal(1, await reclaim.WaitAsync(NoWait));
        Assert.True(Assert.Single(await heartbeat.WaitAsync(NoWait)).Renewed);
        var row = Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal((10L, 10L), (row.Consumed, row.Reserved));
    }

    [Fact]
    public async Task TheReclaimAndTheSweep_LockTheBudgetRowsBeforeTheReservationRow_SoTheyNeverDeadlock()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("drained", limit: 100);
        var segment = Guid.NewGuid();
        var member = await LeaseRunSlotAsync(store, segment);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(member, 10, budget), T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(await LeaseSlotAsync(store), 5, budget), T0, transaction));

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var reclaim = Task.Run(async () => await store.ReclaimAsync(T0, 32));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, reclaim);
        var sweep = Task.Run(async () => await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, reclaim, sweep);
        await transaction.RollbackAsync();

        Assert.Equal(1, await reclaim.WaitAsync(NoWait));
        Assert.Equal(1, await sweep.WaitAsync(NoWait));
        Assert.Equal((0, 0), (faults.Absorbed, faults.Terminal));
        Assert.Null(await store.GetWorkflowAsync(segment));
        var row = Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal((10L, 0L), (row.Consumed, row.Reserved));
    }

    [Fact]
    public async Task AReserveOfAJobOutsideAnyWorkflow_LocksNoWorkflowKeyRange_SoACallerThatHoldsItsBudgetCanStartARun()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("standalone", limit: 100);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(BudgetSetResult.Changed, await store.SetBudgetAsync(budget with { Limit = 200 }, null, T0, transaction));

        var reserve = Task.Run(async () => await store.ReserveAsync(Reservation(slot, 10, budget), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, reserve);
        var run = slot.JobId;
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [Job($"budget-{run:N}")] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))],
            transaction: transaction));
        await transaction.CommitAsync();

        Assert.IsType<BudgetReserveResult.Reserved>(await reserve.WaitAsync(NoWait));
    }

    // A SNAPSHOT transaction cannot lock a row version newer than its snapshot, so SQL Server ends it with an update
    // conflict. The other isolation levels lock the latest committed row.
    [Theory]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task AReserveInACallersTransaction_FailsOnlyUnderSnapshot_WhenItsBudgetRowChangedAfterTheTransactionBegan(IsolationLevel level)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var budget = Hard("changed", limit: 100);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var slot = await LeaseSlotAsync(store);
        var reservation = Reservation(slot, 10, budget);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(level);
        await FirstReadAsync(transaction, slot.JobId);
        Assert.Equal(BudgetSetResult.Changed, await store.SetBudgetAsync(budget with { Limit = 200 }, null, T0));

        if (level == IsolationLevel.Snapshot)
        {
            var conflict = await Assert.ThrowsAsync<SqlException>(async () => await store.ReserveAsync(reservation, T0, transaction));
            Assert.Equal(SnapshotUpdateConflict, conflict.Number);
            Assert.Null(transaction.Connection);
            Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservation.ReservationId, 1));
            Assert.Equal(0L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
        }
        else
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0, transaction));
            await transaction.CommitAsync();
            Assert.Equal(10L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
        }
    }

    // A reserve adds lines and leaves its budget row as it is, so a SNAPSHOT reserve locks that row without a conflict
    // after another reserve committed lines on it. It reads what is reserved with READCOMMITTEDLOCK, which counts
    // those lines.
    [Fact]
    public async Task AReserveInASnapshotTransaction_CountsTheLinesCommittedAfterItsSnapshot_AndKeepsTheHardLimit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var budget = Hard("snapshot-lines", limit: 10);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var (first, second) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot);
        await FirstReadAsync(transaction, second.JobId);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(first, 10, budget), T0));

        var refused = Assert.IsType<BudgetReserveResult.Denied>(await store.ReserveAsync(Reservation(second, 5, budget), T0, transaction));
        Assert.Equal(budget.BudgetKey, refused.BudgetKey);
        await transaction.CommitAsync();
        Assert.Equal(10L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
    }

    // A close reads its reservation's lines and then waits for a budget row. In a REPEATABLE READ or SERIALIZABLE
    // transaction a plain read would hold the lines' shared locks while it waits, and the budget row's holder could
    // then not close the same reservation, whose last write updates those lines.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task ACloseThatWaitsForABudgetRow_HoldsNoLockOnItsLines_SoTheHolderClosesTheSameReservation(IsolationLevel level)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("close-lines", limit: 100);
        var reservation = Reservation(await LeaseSlotAsync(store), 10, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        var other = Reservation(await LeaseSlotAsync(store), 10, budget);
        await using var holder = await SqlServerTestDatabase.OpenAsync();
        await using var holding = (SqlTransaction)await holder.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(other, T0, holding));
        await using var closer = await SqlServerTestDatabase.OpenAsync();
        await using var closing = (SqlTransaction)await closer.BeginTransactionAsync(level);

        var settle = Task.Run(async () => await store.SettleAsync(reservation.ReservationId, 4, closing));
        Task release = Task.CompletedTask;
        try
        {
            await SqlServerLockWaits.UntilBlockedByAsync(holder, settle);
            var releasing = store.ReleaseAsync(reservation.ReservationId, holding).AsTask();
            release = releasing;
            Assert.Equal(BudgetCloseResult.Closed, await releasing.WaitAsync(NoWait));
            await holding.CommitAsync();

            Assert.Equal(BudgetCloseResult.AlreadyClosed, await settle.WaitAsync(NoWait));
            await closing.CommitAsync();
        }
        catch
        {
            await SqlServerLockWaits.UnwindAsync((closing, settle), (holding, release));
            throw;
        }
    }

    // A close's write reads and updates its reservation's lines. Under SERIALIZABLE a plain read or update of them
    // would lock the key range up to the next reservation's lines, which an open reserve of another budget holds, and
    // that reserve's holder could then not close the same reservation.
    [Fact]
    public async Task ASerializableClose_LocksNoKeyRangePastItsLines_SoTheHolderOfTheNextReservationClosesTheSame()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (closed, other) = (Hard("range-closed", limit: 100), Hard("range-other", limit: 100));
        var reservation = Reservation(await LeaseSlotAsync(store), 10, closed) with
        {
            ReservationId = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        };
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        var next = Reservation(await LeaseSlotAsync(store), 10, other) with
        {
            ReservationId = Guid.Parse("00000000-0000-0000-0000-000000000002"),
        };
        await using var holder = await SqlServerTestDatabase.OpenAsync();
        await using var holding = (SqlTransaction)await holder.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(next, T0, holding));
        await using var closer = await SqlServerTestDatabase.OpenAsync();
        await using var closing = (SqlTransaction)await closer.BeginTransactionAsync(IsolationLevel.Serializable);

        var settle = Task.Run(async () => await store.SettleAsync(reservation.ReservationId, 4, closing));
        Task release = Task.CompletedTask;
        try
        {
            await SqlServerLockWaits.UntilDoneOrBlockedByAsync(holder, settle);
            var releasing = Task.Run(async () => await store.ReleaseAsync(reservation.ReservationId, holding));
            release = releasing;

            Assert.Equal(BudgetCloseResult.Closed, await settle.WaitAsync(NoWait));
            await closing.CommitAsync();
            Assert.Equal(BudgetCloseResult.AlreadyClosed, await releasing.WaitAsync(NoWait));
            await holding.CommitAsync();
        }
        catch
        {
            await SqlServerLockWaits.UnwindAsync((closing, settle), (holding, release));
            throw;
        }
        Assert.Equal(4, Assert.Single(await store.GetBudgetsAsync([closed.BudgetKey])).Consumed);
    }

    // SqlClient's pool keeps a session's isolation level from its previous user, and the budget read runs outside a
    // transaction. On a session left at READ UNCOMMITTED, a plain read would count the lines of a reserve that has not
    // committed, and a held run could stay held on them.
    [Fact]
    public async Task GetBudgets_OnAPooledSessionLeftAtReadUncommitted_CountsOnlyCommittedReservations()
    {
        var setup = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var budget = Hard("pooled-read", limit: 100);
        Assert.Equal(BudgetSetResult.Created, await setup.SetBudgetAsync(budget, null, T0));
        var pooled = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString)
        {
            ApplicationName = $"read-uncommitted-{Guid.NewGuid():N}",
            MaxPoolSize = 1,
        }.ConnectionString;
        var store = new SqlServerJobStore(new SqlServerStoreOptions { ConnectionString = pooled });
        Assert.Equal(0, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
        await using (var earlier = new SqlConnection(pooled))
        {
            await earlier.OpenAsync();
            await using var level = new SqlCommand("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED", earlier);
            await level.ExecuteNonQueryAsync();
        }
        await using var reserving = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await reserving.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(
            await setup.ReserveAsync(Reservation(await LeaseSlotAsync(setup), 40, budget), T0, transaction));

        Assert.Equal(0, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
        await transaction.RollbackAsync();
    }

    // Two funded reserves on two existing budgets in SERIALIZABLE transactions, each paused before its audit record
    // while the test holds the audit horizon's writer lock. A plain existence check of a reservation or a record would
    // hold a key-range lock on the gap the other one inserts into, and the two inserts would deadlock.
    [Fact]
    public async Task TwoFundedReservesOnTwoBudgetsInSerializableTransactions_LockNoKeyRangeTheOtherInsertsInto()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (budgetA, budgetB) = (Hard("serializable-a", limit: 100), Hard("serializable-b", limit: 100));
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budgetA, null, T0));
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budgetB, null, T0));
        var first = await FundedReservationAsync(store, Guid.NewGuid()) with { Lines = [budgetA] };
        var second = await FundedReservationAsync(store, Guid.NewGuid()) with { Lines = [budgetB] };
        await using var gate = await SqlServerTestDatabase.OpenAsync();
        await using var gating = (SqlTransaction)await gate.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            """
            DECLARE @lock int;
            EXEC @lock = sp_getapplock @Resource = N'backwave.agent_audit.0', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            EXEC @lock = sp_getapplock @Resource = N'backwave.agent_audit.1', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            """,
            gate, gating))
        {
            await hold.ExecuteNonQueryAsync();
        }
        await using var a = await SqlServerTestDatabase.OpenAsync();
        await using var b = await SqlServerTestDatabase.OpenAsync();
        await using var ta = (SqlTransaction)await a.BeginTransactionAsync(IsolationLevel.Serializable);
        await using var tb = (SqlTransaction)await b.BeginTransactionAsync(IsolationLevel.Serializable);

        var reserves = new[]
        {
            Task.Run(async () => await store.ReserveAsync(first, T0, ta)),
            Task.Run(async () => await store.ReserveAsync(second, T0, tb)),
        };
        var outcomes = Task.WhenAll(reserves.Select(async reserve =>
        {
            try
            {
                return (object)await reserve;
            }
            catch (SqlException exception)
            {
                return exception;
            }
        }));
        try
        {
            await SqlServerLockWaits.UntilQueuedBehindAsync(gate, reserves);
        }
        finally
        {
            await gating.CommitAsync();
        }

        Assert.All(await outcomes.WaitAsync(NoWait), outcome => Assert.IsType<BudgetReserveResult.Reserved>(outcome));
        await ta.CommitAsync();
        await tb.CommitAsync();
    }

    // A budget key is visible ASCII, stored as varchar. A key no budget can have must match none, not the budget its
    // conversion to varchar happens to name.
    [Fact]
    public async Task GetBudgets_ForAKeyNoBudgetCanHave_ReturnsNoOtherBudget()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var longest = new string('k', NewBudget.MaxKeyLength);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(Hard("cafe", limit: 10), null, T0));
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(Hard(longest, limit: 10), null, T0));

        var rows = await store.GetBudgetsAsync(["cafe", "caf\u0113", longest + "x"]);

        Assert.Equal(["cafe"], rows.Select(r => r.BudgetKey));
    }

    private static SqlServerJobStore PausingAt(string failpoint, TaskCompletionSource paused, TaskCompletionSource resume) => new(new SqlServerStoreOptions
    {
        ConnectionString = SqlServerTestDatabase.ConnectionString,
        FaultHook = async (name, _) =>
        {
            if (name == failpoint && paused.TrySetResult())
            {
                await resume.Task;
            }
        },
    });

    // A SNAPSHOT transaction's snapshot begins at its first read.
    private static async Task FirstReadAsync(SqlTransaction transaction, Guid jobId)
    {
        await using var read = new SqlCommand("SELECT count(*) FROM backwave.jobs WHERE job_id = @id", transaction.Connection, transaction);
        read.Parameters.AddWithValue("id", jobId);
        Assert.Equal(1, (int)(await read.ExecuteScalarAsync())!);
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
