using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.SqlServer.Tests;

public sealed record DeadlockProbe(string Name);

public sealed class DeadlockProbeHandler(DeadlockProbeRecorder recorder) : IJobHandler<DeadlockProbe>
{
    public Task HandleAsync(DeadlockProbe job, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Handled.TrySetResult(job.Name);
        return Task.CompletedTask;
    }
}

public sealed class DeadlockProbeRecorder
{
    public TaskCompletionSource<string> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[JsonSerializable(typeof(DeadlockProbe))]
internal sealed partial class DeadlockProbeJsonContext : JsonSerializerContext;

/// <summary>
/// The host retries a transient store fault on the next poll and fail-stops the Worker Group on any other.
/// Microsoft.Data.SqlClient leaves IsTransient false on a deadlock victim (1205), so the adapter has to
/// classify it itself. Otherwise a deadlock that outlasts the store's bounded retry halts the group.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerTransientFaultTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_deadlock_victim_is_a_transient_fault_and_a_syntax_error_is_not()
    {
        IJobStore store = await SqlServerTestDatabase.CreateFreshStoreAsync();

        var deadlock = await DeadlockVictimAsync();
        var syntax = await Assert.ThrowsAsync<SqlException>(async () =>
        {
            await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELEKT 1", connection);
            await command.ExecuteNonQueryAsync();
        });

        Assert.Equal(1205, deadlock.Number);
        Assert.False(deadlock.IsTransient);
        var classifier = Assert.IsAssignableFrom<IStoreFaultClassifier>(store);
        Assert.True(classifier.IsTransientFault(deadlock));
        Assert.False(classifier.IsTransientFault(syntax));
    }

    [Fact]
    public async Task A_deadlock_the_retry_gives_up_on_is_counted_as_a_transient_store_fault()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var store = DeadlockingClaims(deadlock, () => true);
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", T0), T0);

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var thrown = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.ClaimAsync(new ClaimRequest("w", ["default"], 1, TimeSpan.FromMinutes(1), T0)));

        Assert.Equal(1205, thrown.Number);
        Assert.Equal(4, faults.Absorbed);
        Assert.Equal(0, faults.Terminal);
    }

    [Fact]
    public async Task A_retention_sweep_the_retry_gives_up_on_counts_its_last_deadlock_too()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? Task.FromException(deadlock) : Task.CompletedTask,
        });

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var thrown = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));

        Assert.Equal(1205, thrown.Number);
        Assert.Equal(4, faults.Absorbed);
        Assert.Equal(0, faults.Terminal);
    }

    [Fact]
    public async Task A_deadlock_that_outlasts_the_retry_degrades_the_worker_group_and_never_halts_it()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var deadlocking = true;
        var store = DeadlockingClaims(deadlock, () => Volatile.Read(ref deadlocking));

        var recorder = new DeadlockProbeRecorder();
        var provider = new ServiceCollection()
            .AddSingleton(recorder)
            .AddTransient<IJobHandler<DeadlockProbe>, DeadlockProbeHandler>()
            .BuildServiceProvider();
        var registry = new JobRegistry(
        [
            JobRegistration.Create<DeadlockProbe, DeadlockProbeHandler>(
                "deadlock-probe", DeadlockProbeJsonContext.Default.DeadlockProbe),
        ]);
        var health = new BackWaveHealth();
        var service = new WorkerGroupService(
            new WorkerGroupOptions
            {
                Name = "deadlocked-workers",
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = TimeSpan.FromMilliseconds(200),
                LeaseDuration = TimeSpan.FromSeconds(30),
            },
            store, registry,
            provider.GetRequiredService<IServiceScopeFactory>(),
            health, NullLogger<WorkerGroupService>.Instance);
        await new BackWaveClient(store, registry).EnqueueAsync(new DeadlockProbe("deadlocked"), DateTimeOffset.UtcNow);

        try
        {
            await service.StartAsync(CancellationToken.None);

            await WaitUntilAsync(() => health.DegradedGroups.ContainsKey("deadlocked-workers"));
            Assert.False(health.HaltedGroups.ContainsKey("deadlocked-workers"), "a deadlock must not fail-stop the group");
            Assert.False(recorder.Handled.Task.IsCompleted, "nothing runs while every claim deadlocks");

            Volatile.Write(ref deadlocking, false);
            Assert.Equal("deadlocked", await recorder.Handled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitUntilAsync(() => !health.DegradedGroups.ContainsKey("deadlocked-workers"));
            Assert.False(health.HaltedGroups.ContainsKey("deadlocked-workers"));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // Every claim attempt, retries included, loses the same real deadlock until deadlocking turns false.
    private static SqlServerJobStore DeadlockingClaims(SqlException deadlock, Func<bool> deadlocking) => new(
        new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "claim" && deadlocking() ? Task.FromException(deadlock) : Task.CompletedTask,
        });

    // Two sessions lock the two rows in opposite order, so SQL Server must kill one of them.
    private static async Task<SqlException> DeadlockVictimAsync()
    {
        await using var first = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await using var second = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await first.OpenAsync();
        await second.OpenAsync();
        await using (var seed = new SqlCommand(
            "INSERT INTO backwave.queue_limits (queue, paused) VALUES ('a', 0), ('b', 0)", first))
        {
            await seed.ExecuteNonQueryAsync();
        }
        await using var firstTx = (SqlTransaction)await first.BeginTransactionAsync();
        await using var secondTx = (SqlTransaction)await second.BeginTransactionAsync();
        await Update(first, firstTx, "a");
        await Update(second, secondTx, "b");

        var results = await Task.WhenAll(Capture(Update(first, firstTx, "b")), Capture(Update(second, secondTx, "a")));
        return Assert.Single(results.OfType<SqlException>());

        static async Task<Exception?> Capture(Task update)
        {
            try
            {
                await update;
                return null;
            }
            catch (SqlException exception)
            {
                return exception;
            }
        }
    }

    private static async Task Update(SqlConnection connection, SqlTransaction transaction, string queue)
    {
        await using var command = new SqlCommand(
            "UPDATE backwave.queue_limits SET paused = 1 WHERE queue = @queue", connection, transaction);
        command.Parameters.AddWithValue("queue", queue);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !condition())
        {
            await Task.Delay(50);
        }
        Assert.True(condition(), "condition was not met within the timeout");
    }
}
