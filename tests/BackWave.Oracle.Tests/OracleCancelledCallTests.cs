using System.Collections.Concurrent;
using System.Diagnostics;
using BackWave.Core;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// A host stop cancels the store calls in flight. Every caller reads OperationCanceledException as the stop
/// and anything else as a store fault, so a call cancelled mid-execute must surface as the former and must
/// not mark its span as an error. The inner exception is the driver's, with ORA-01013 in its error stack. The
/// server reads the cancel only once it stops waiting: a cancel does not cut a lock wait short.
/// </summary>
[Collection("oracle")]
public sealed class OracleCancelledCallTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // Reads are left out: Oracle serves them from undo, so no lock can make one wait on the server.
    public static TheoryData<string> Operations() => ["purge terminal", "heartbeat", "expire leases", "claim"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_call_cancelled_while_it_waits_on_the_server_throws_OperationCanceledException(string operation)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", Now), Now);
        await using var locker = new OracleConnection(OracleTestDatabase.ConnectionString);
        await locker.OpenAsync();
        await using var lockHeld = locker.BeginTransaction();
        await using (var lockJobs = new OracleCommand("LOCK TABLE backwave.jobs IN EXCLUSIVE MODE", locker))
        {
            await lockJobs.ExecuteNonQueryAsync();
        }
        using var spans = new StoreSpanRecorder();
        using var cancel = new CancellationTokenSource();

        var call = Call(store, operation, cancel.Token);
        await WaitUntilBlockedAsync(locker);
        cancel.Cancel();
        await Task.Delay(TimeSpan.FromSeconds(1));
        await lockHeld.RollbackAsync();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(Timeout);
        Assert.Contains("ORA-01013:", Assert.IsType<OracleException>(exception.InnerException).Message);
        Assert.DoesNotContain(spans.Stopped, span => span.Status == ActivityStatusCode.Error);
    }

    // The server reads a cancel at its next check once the lock wait ends. With the shared pool flushed, that
    // check falls in the recursive SQL that reloads the dictionary for the purge's DELETE, so the error stack
    // is ORA-00604 with the ORA-01013 below it.
    [Fact]
    public async Task A_purge_whose_cancel_the_server_reads_inside_recursive_SQL_throws_OperationCanceledException()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", Now), Now);
        await using var locker = new OracleConnection(OracleTestDatabase.ConnectionString);
        await locker.OpenAsync();
        await using var lockHeld = locker.BeginTransaction();
        await RunAsync(locker, "LOCK TABLE backwave.jobs IN EXCLUSIVE MODE");
        using var spans = new StoreSpanRecorder();
        using var cancel = new CancellationTokenSource();

        var call = Call(store, "purge terminal", cancel.Token);
        await CancelInsideRecursiveSqlAsync(locker, lockHeld, cancel);

        AssertCancelReadInsideRecursiveSql(await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(Timeout));
        Assert.DoesNotContain(spans.Stopped, span => span.Status == ActivityStatusCode.Error);
    }

    [Fact]
    // The flush makes the server read this cancel inside recursive SQL in almost every run, not every run, so the
    // assert asks only for the cancel.
    public async Task A_first_use_migration_cancelled_while_it_waits_on_the_server_throws_OperationCanceledException()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        var store = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            AutoMigrate = true,
        });
        await using var locker = new OracleConnection(OracleTestDatabase.ConnectionString);
        await locker.OpenAsync();
        await RunAsync(locker, "UPDATE backwave.schema_version SET version = 9");
        try
        {
            await using var lockHeld = locker.BeginTransaction();
            await RunAsync(locker, "LOCK TABLE backwave.schema_version IN EXCLUSIVE MODE");
            using var cancel = new CancellationTokenSource();

            var call = Call(store, "purge terminal", cancel.Token);
            await CancelInsideRecursiveSqlAsync(locker, lockHeld, cancel);

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(Timeout);
            Assert.Contains("ORA-01013:", Assert.IsType<OracleException>(exception.InnerException).Message);
        }
        finally
        {
            // The other tests share this schema.
            await OracleMigrator.MigrateAsync(OracleTestDatabase.ConnectionString);
        }
    }

    private static Task Call(OracleJobStore store, string operation, CancellationToken cancellationToken) => operation switch
    {
        "purge terminal" => store.PurgeTerminalAsync(
            TerminalStateClass.SucceededOrCancelled, Now, 100, cancellationToken).AsTask(),
        "heartbeat" => store.HeartbeatAsync("w", [Guid.NewGuid()], Lease, Now, cancellationToken).AsTask(),
        "expire leases" => store.ExpireLeasesAsync(
            Now, 100, ["default"], new RetryPolicy().ToDisposition(), cancellationToken).AsTask(),
        "claim" => store.ClaimAsync(new ClaimRequest("w", ["default"], 1, Lease, Now), cancellationToken).AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    private static async Task CancelInsideRecursiveSqlAsync(
        OracleConnection locker, OracleTransaction lockHeld, CancellationTokenSource cancel)
    {
        await WaitUntilBlockedAsync(locker);
        cancel.Cancel();
        await Task.Delay(TimeSpan.FromSeconds(1));
        await using (var system = new OracleConnection(OracleTestDatabase.SystemConnectionString))
        {
            await system.OpenAsync();
            await RunAsync(system, "ALTER SYSTEM FLUSH SHARED_POOL");
        }
        await lockHeld.RollbackAsync();
    }

    private static void AssertCancelReadInsideRecursiveSql(OperationCanceledException exception)
    {
        var inner = Assert.IsType<OracleException>(exception.InnerException);
        Assert.Contains("ORA-00604:", inner.Message);
        Assert.Contains("ORA-01013:", inner.Message);
    }

    private static async Task RunAsync(OracleConnection connection, string sql)
    {
        await using var command = new OracleCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitUntilBlockedAsync(OracleConnection locker)
    {
        await using var sid = new OracleCommand("SELECT SYS_CONTEXT('USERENV', 'SID') FROM dual", locker);
        var lockerSession = Convert.ToInt32(await sid.ExecuteScalarAsync());
        await using var probe = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await probe.OpenAsync();
        await using var blocked = new OracleCommand(
            "SELECT COUNT(*) FROM v$session WHERE blocking_session = :locker", probe);
        blocked.Parameters.Add("locker", lockerSession);
        var deadline = DateTime.UtcNow + Timeout;
        while (Convert.ToInt32(await blocked.ExecuteScalarAsync()) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the store call never waited on the locked table");
            await Task.Delay(20);
        }
    }

    private sealed class StoreSpanRecorder : IDisposable
    {
        private readonly ActivityListener _listener;

        public ConcurrentBag<Activity> Stopped { get; } = [];

        public StoreSpanRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == OracleDiagnostics.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = Stopped.Add,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }
}
