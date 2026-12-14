using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Jobs;
using BackWave.Sqlite.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackWave.Sqlite.Tests;

public sealed record StopProbe(string Name);

public sealed class StopProbeHandler(StopProbeRecorder recorder) : IJobHandler<StopProbe>
{
    public async Task HandleAsync(StopProbe job, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}

public sealed class StopProbeRecorder
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[JsonSerializable(typeof(StopProbe))]
internal sealed partial class StopProbeJsonContext : JsonSerializerContext;

/// <summary>
/// A host stop that lands while a Worker Group's store call waits on another writer's lock is a clean stop:
/// no Warning, no Degraded report, no halt.
/// </summary>
public sealed class SqliteHostStopTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("expire leases")]
    [InlineData("heartbeat")]
    public async Task A_stop_that_cuts_a_call_waiting_on_the_write_lock_short_is_a_clean_stop(string operation)
    {
        var path = Path.Combine(Path.GetTempPath(), $"backwave_sqlite_stop_{Guid.NewGuid():N}.db");
        await using var store = new SqliteJobStore(new SqliteStoreOptions
        {
            ConnectionString = $"Data Source={path}",
            AutoMigrate = true,
            BusyTimeout = TimeSpan.FromSeconds(3),
        });
        var recorder = new StopProbeRecorder();
        await using var provider = new ServiceCollection()
            .AddSingleton(recorder)
            .AddTransient<IJobHandler<StopProbe>, StopProbeHandler>()
            .BuildServiceProvider();
        var registry = new JobRegistry(
        [
            JobRegistration.Create<StopProbe, StopProbeHandler>("stop-probe", StopProbeJsonContext.Default.StopProbe),
        ]);
        var client = new BackWaveClient(store, registry);
        var health = new BackWaveHealth();
        var logs = new CutShortLogs();
        var service = new WorkerGroupService(
            new WorkerGroupOptions
            {
                Name = "workers",
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = TimeSpan.FromMilliseconds(50),
                HeartbeatInterval = TimeSpan.FromMilliseconds(50),
                MaintenanceInterval = operation == "expire leases" ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1),
                Retention = null,
            },
            store, registry, provider.GetRequiredService<IServiceScopeFactory>(), health, logs);
        await using var hog = new SqliteConnection(
            SqliteConnectionStringNormalizer.Normalize($"Data Source={path}", TimeSpan.FromSeconds(5)));
        try
        {
            if (operation == "heartbeat")
            {
                await client.EnqueueAsync(new StopProbe("running"), DateTimeOffset.UtcNow);
                await service.StartAsync(CancellationToken.None);
                await recorder.Started.Task.WaitAsync(Timeout);
            }
            else
            {
                await store.CountJobsAsync();
            }

            // Another writer holds the write lock, so the group's next write waits on it.
            await hog.OpenAsync();
            var writer = hog.BeginTransaction(deferred: false);
            if (operation == "expire leases")
            {
                await service.StartAsync(CancellationToken.None);
            }
            await Task.Delay(500);

            // The stop cuts the wait short. The other writer lets go once the group has seen the cut call fail, so
            // the hand-back's relinquish is not the call that waits.
            var stopping = service.StopAsync(CancellationToken.None);
            await logs.CutCallSeen.WaitAsync(Timeout);
            writer.Rollback();
            await stopping.WaitAsync(Timeout);

            Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
            Assert.Empty(health.HaltedGroups);
            Assert.Empty(health.DegradedGroups);
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning);
            var cut = Assert.Single(logs.Entries, e => e.EventId == 2007);
            Assert.Equal(LogLevel.Debug, cut.Level);
            Assert.IsType<SqliteException>(cut.Exception?.InnerException);
        }
        finally
        {
            await hog.CloseAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    private sealed class CutShortLogs : ILogger<WorkerGroupService>
    {
        private readonly TaskCompletionSource _cutCallSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<(LogLevel Level, int EventId, Exception? Exception)> Entries { get; } = [];

        // Completes on the first log entry that carries the provider error of the call the stop cut short.
        public Task CutCallSeen => _cutCallSeen.Task;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, eventId.Id, exception));
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is SqliteException)
                {
                    _cutCallSeen.TrySetResult();
                }
            }
        }
    }
}
