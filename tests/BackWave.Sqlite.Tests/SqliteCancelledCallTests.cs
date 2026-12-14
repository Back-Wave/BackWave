using System.Collections.Concurrent;
using System.Diagnostics;
using BackWave.Core;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

/// <summary>
/// A host stop cancels the store calls in flight. Microsoft.Data.Sqlite does not cut a busy wait short: it
/// waits out the busy timeout and then throws a SqliteException, so the store must turn that into the
/// OperationCanceledException every caller treats as the stop, and must not count it as a store fault.
/// </summary>
public sealed class SqliteCancelledCallTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // A read never waits on the writer under WAL, so only the calls that write are here.
    public static TheoryData<string> Operations() => ["purge terminal", "heartbeat", "expire leases", "claim"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_call_cancelled_while_it_waits_on_the_write_lock_throws_OperationCanceledException(string operation)
    {
        var path = Path.Combine(Path.GetTempPath(), $"backwave_sqlite_cancel_{Guid.NewGuid():N}.db");
        await using var store = new SqliteJobStore(new SqliteStoreOptions
        {
            ConnectionString = $"Data Source={path}",
            AutoMigrate = true,
            BusyTimeout = TimeSpan.FromSeconds(2),
        });
        try
        {
            await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", Now), Now);
            await using var hog = new SqliteConnection(
                SqliteConnectionStringNormalizer.Normalize($"Data Source={path}", TimeSpan.FromSeconds(5)));
            await hog.OpenAsync();
            await using var writer = hog.BeginTransaction(deferred: false);
            using var spans = new StoreSpanRecorder();
            using var cancel = new CancellationTokenSource();

            var call = Call(store, operation, cancel.Token);
            await Task.Delay(300);
            cancel.Cancel();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(Timeout);
            Assert.IsType<SqliteException>(exception.InnerException);
            Assert.Equal(cancel.Token, exception.CancellationToken);
            Assert.DoesNotContain(spans.Stopped, span => span.Status == ActivityStatusCode.Error);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    // Run off the test's thread: the driver waits out a busy timeout synchronously, so the call must not
    // hold the thread that cancels it.
    private static Task Call(SqliteJobStore store, string operation, CancellationToken cancellationToken) => Task.Run(
        () => operation switch
        {
            "purge terminal" => store.PurgeTerminalAsync(
                TerminalStateClass.SucceededOrCancelled, Now, 100, cancellationToken).AsTask(),
            "heartbeat" => store.HeartbeatAsync("w", [Guid.NewGuid()], Lease, Now, cancellationToken).AsTask(),
            "expire leases" => store.ExpireLeasesAsync(
                Now, 100, ["default"], new RetryPolicy().ToDisposition(), cancellationToken).AsTask(),
            "claim" => store.ClaimAsync(new ClaimRequest("w", ["default"], 1, Lease, Now), cancellationToken).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        },
        CancellationToken.None);

    private sealed class StoreSpanRecorder : IDisposable
    {
        private readonly ActivityListener _listener;

        public ConcurrentBag<Activity> Stopped { get; } = [];

        public StoreSpanRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SqliteDiagnostics.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = Stopped.Add,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }
}
