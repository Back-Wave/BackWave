using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Postgres budgets beyond the Conformance clauses, against writers on other connections: a reserve reads what
/// is reserved under the budget's lock, reservations on many connections keep every Hard limit without a deadlock,
/// and the sweep and the reclaim read a reservation's state again under the locks, so a settle that closed it
/// first is charged once.
/// </summary>
[Collection("postgres")]
public sealed class PostgresBudgetTests
{
    private const string Writer = "budget-writer";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReserve_WaitsForAnOpenReserveOnItsBudget_AndCountsItsBound(bool commit)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var budget = Hard("held", limit: 10);
        var (holder, waiter) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(Reservation(holder, 6, budget), T0, transaction));

        var other = Task.Run(async () => await store.ReserveAsync(Reservation(waiter, 6, budget), T0));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal<BudgetReserveResult>(
            commit ? new BudgetReserveResult.Denied(budget.BudgetKey, BudgetDenial.Exhausted) : new BudgetReserveResult.Reserved(),
            await other);
        Assert.Equal(6L, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).Reserved);
    }

    [Fact]
    public async Task ReservationsOnManyConnections_KeepEveryHardLimit_AndNeverDeadlock()
    {
        await using var fresh = await PostgresTestDatabase.CreateFreshStoreAsync();
        await using var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString) { MaxPoolSize = 64 }.ConnectionString,
        });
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
    public async Task TheSweep_WaitsForAnOpenSettleOfItsSegment_AndChargesTheReservationOnce(bool commit)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var run = Guid.NewGuid();
        var slot = await LeaseRunSlotAsync(store, run);
        var (runBudget, shared) = (Hard($"run:{run:N}", limit: 50, workflowId: run), Hard("sweep-shared", limit: 100));
        var reservation = Reservation(slot, 10, runBudget, shared);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 4, transaction));

        var purge = Task.Run(async () => await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 500));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(1, await purge);
        Assert.Null(await store.GetWorkflowAsync(run));
        var row = Assert.Single(await store.GetBudgetsAsync([runBudget.BudgetKey, shared.BudgetKey]));
        Assert.Equal((shared.BudgetKey, commit ? 4L : 10L, 0L), (row.BudgetKey, row.Consumed, row.Reserved));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservation.ReservationId, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheReclaim_WaitsForAnOpenSettle_AndChargesTheReservationOnce(bool commit)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var budget = Hard("reclaim-shared", limit: 100);
        var reservation = Reservation(await LeaseSlotAsync(store), 10, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 4, transaction));

        var reclaim = Task.Run(async () => await store.ReclaimAsync(T0 + Lease, 32));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await reclaim);
        var row = Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal((commit ? 4L : 10L, 0L), (row.Consumed, row.Reserved));
    }

    [Fact]
    public async Task ARunStart_SetsTheTermsOfABudgetItsRunAlreadyOwns_AndLeavesABudgetItDoesNotOwn()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var run = Guid.NewGuid();
        var (owned, otherOwner, otherUnit) = (Hard($"run:{run:N}", 10, run), Hard("start-other-owner", 10, Guid.NewGuid()), Hard("start-other-unit", 10, run));
        await using (var connection = await OpenAsync())
        {
            await using var seed = new NpgsqlCommand(
                """
                INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                VALUES (@owned, 0, 'tokens', 10, 3, @run), (@otherOwner, 0, 'tokens', 10, 3, @other), (@otherUnit, 0, 'calls', 10, 3, @run)
                """, connection);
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

    private static NewBudget Hard(string key, long limit, Guid? workflowId = null)
        => new() { BudgetKey = key, Mode = BudgetMode.Hard, Unit = "tokens", Limit = limit, WorkflowId = workflowId };

    private static BudgetReservation Reservation(JobRecord slot, long bound, params NewBudget[] lines) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = slot.WorkflowId ?? slot.JobId,
        JobId = slot.JobId,
        Attempt = slot.Attempt,
        Bound = bound,
        Lines = lines,
    };

    private static async Task<JobRecord> LeaseSlotAsync(PostgresJobStore store)
    {
        var job = Job($"budget-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, Lease, T0)));
    }

    private static async Task<JobRecord> LeaseRunSlotAsync(PostgresJobStore store, Guid run)
    {
        var member = Job($"budget-{run:N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = run, Members = [member] }, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [member.Queue], 1, Lease, T0)));
    }

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "budget-probe", "{}"u8.ToArray(), queue, T0);

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
