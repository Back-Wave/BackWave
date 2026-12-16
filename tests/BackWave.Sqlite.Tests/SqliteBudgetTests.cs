using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

/// <summary>
/// SQLite turns an integer sum that overflows into a REAL,
/// which still reads back as the largest integer, so the conformance clauses cannot see it: a charge, the
/// reclaim, and the purge must store consumed as the INTEGER it stops at.
/// </summary>
public sealed class SqliteBudgetTests
{
    private const string Queue = "budget";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly NewBudget Counting = new() { BudgetKey = "counting", Mode = BudgetMode.Soft, Unit = "tokens" };

    [Fact]
    public async Task A_settle_past_the_largest_integer_stores_the_largest_integer()
    {
        await using var temp = TempSqliteStore.Create();
        await SpendAllButAsync(temp.Store, 5);

        var past = await ReserveAsync(temp.Store, await LeaseAsync(temp.Store), bound: null);
        Assert.Equal(BudgetCloseResult.Closed, await temp.Store.SettleAsync(past.ReservationId, 10));

        Assert.Equal(("integer", long.MaxValue), await StoredConsumedAsync(temp));
    }

    [Fact]
    public async Task The_reclaim_past_the_largest_integer_stores_the_largest_integer()
    {
        await using var temp = TempSqliteStore.Create();
        await SpendAllButAsync(temp.Store, 5);
        await ReserveAsync(temp.Store, await LeaseAsync(temp.Store), bound: 10);

        Assert.Equal(1, await temp.Store.ReclaimAsync(T0 + Lease, limit: 32));

        Assert.Equal(("integer", long.MaxValue), await StoredConsumedAsync(temp));
    }

    [Fact]
    public async Task The_purge_of_a_run_whose_bounds_pass_the_largest_integer_stores_the_largest_integer()
    {
        await using var temp = TempSqliteStore.Create();
        await SpendAllButAsync(temp.Store, 5);
        var run = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await temp.Store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [new NewJob(Guid.NewGuid(), "member", default, Queue, T0)] }, T0));
        var slot = Assert.Single(await temp.Store.ClaimAsync(new ClaimRequest("w", [Queue], 1, Lease, T0)));
        await ReserveAsync(temp.Store, slot, bound: long.MaxValue);
        await ReserveAsync(temp.Store, slot, bound: long.MaxValue);
        Assert.Equal(OutcomeResult.Applied, await temp.Store.ReportOutcomeAsync(slot.JobId, "w", slot.Attempt, new JobOutcome.Success(), T0));

        while (await temp.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 32) > 0)
        {
        }

        Assert.Null(await temp.Store.GetWorkflowAsync(run));
        Assert.Equal(("integer", long.MaxValue), await StoredConsumedAsync(temp));
    }

    [Fact]
    public async Task Concurrent_reserves_on_one_Hard_budget_stay_within_its_limit_and_none_fails_busy()
    {
        await using var temp = TempSqliteStore.Create();
        var hard = new NewBudget { BudgetKey = "race", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 41 };
        Assert.Equal(BudgetSetResult.Created, await temp.Store.SetBudgetAsync(hard, null, T0));
        var reservations = new List<BudgetReservation>();
        for (var i = 0; i < 64; i++)
        {
            var slot = await LeaseAsync(temp.Store);
            reservations.Add(Reservation(slot, 2, hard));
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reserves = reservations.Select(reservation => Task.Run(async () =>
        {
            await start.Task;
            return await temp.Store.ReserveAsync(reservation, T0);
        })).ToList();
        start.SetResult();
        var results = await Task.WhenAll(reserves);

        Assert.Equal(20, results.Count(r => r is BudgetReserveResult.Reserved));
        Assert.All(
            results.Where(r => r is not BudgetReserveResult.Reserved),
            denied => Assert.Equal(new BudgetReserveResult.Denied(hard.BudgetKey, BudgetDenial.Exhausted), denied));
        var row = Assert.Single(await temp.Store.GetBudgetsAsync([hard.BudgetKey]));
        Assert.Equal((0L, 40L), (row.Consumed, row.Reserved));
    }

    private static async Task SpendAllButAsync(SqliteJobStore store, long left)
    {
        var spent = await ReserveAsync(store, await LeaseAsync(store), bound: null);
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(spent.ReservationId, long.MaxValue - left));
    }

    private static async Task<JobRecord> LeaseAsync(SqliteJobStore store)
    {
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "slot", default, Queue, T0), T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w", [Queue], 1, Lease, T0)));
    }

    private static async Task<BudgetReservation> ReserveAsync(SqliteJobStore store, JobRecord slot, long? bound)
    {
        var reservation = Reservation(slot, bound, Counting);
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        return reservation;
    }

    private static BudgetReservation Reservation(JobRecord slot, long? bound, NewBudget budget) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = slot.WorkflowId ?? slot.JobId,
        JobId = slot.JobId,
        Attempt = slot.Attempt,
        Bound = bound,
        Lines = [budget],
    };

    private static async Task<(string Type, long Value)> StoredConsumedAsync(TempSqliteStore temp)
    {
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT typeof(consumed), consumed FROM backwave_agent_budgets WHERE budget_key = $key";
        command.Parameters.AddWithValue("$key", Counting.BudgetKey);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1));
    }
}
