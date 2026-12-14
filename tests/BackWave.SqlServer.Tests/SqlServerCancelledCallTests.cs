using System.Collections.Concurrent;
using System.Diagnostics;
using BackWave.Core;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// A host stop cancels the store calls in flight. SqlClient reports a command cancelled mid-execute as a
/// SqlException, so the store must turn it into the OperationCanceledException every caller treats as the
/// stop, and must not count it as a store fault.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerCancelledCallTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static TheoryData<string> Operations() => ["purge terminal", "heartbeat", "expire leases", "claim", "count jobs"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_call_cancelled_while_it_waits_on_the_server_throws_OperationCanceledException(string operation)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", Now), Now);
        await using var locker = await LockJobsTableAsync();
        using var spans = new StoreSpanRecorder();
        using var cancel = new CancellationTokenSource();

        var call = Call(store, operation, cancel.Token);
        await WaitUntilBlockedAsync(locker);
        cancel.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(Timeout);
        Assert.IsType<SqlException>(exception.InnerException);
        Assert.Equal(cancel.Token, exception.CancellationToken);
        Assert.DoesNotContain(spans.Stopped, span => span.Status == ActivityStatusCode.Error);
    }

    private static Task Call(SqlServerJobStore store, string operation, CancellationToken cancellationToken) => operation switch
    {
        "purge terminal" => store.PurgeTerminalAsync(
            TerminalStateClass.SucceededOrCancelled, Now, 100, cancellationToken).AsTask(),
        "heartbeat" => store.HeartbeatAsync("w", [Guid.NewGuid()], Lease, Now, cancellationToken).AsTask(),
        "expire leases" => store.ExpireLeasesAsync(
            Now, 100, ["default"], new RetryPolicy().ToDisposition(), cancellationToken).AsTask(),
        "claim" => store.ClaimAsync(new ClaimRequest("w", ["default"], 1, Lease, Now), cancellationToken).AsTask(),
        "count jobs" => store.CountJobsAsync(cancellationToken).AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    // A transaction on its own connection that holds an exclusive lock on the whole jobs table, so every
    // statement the store sends against it, reads under row versioning included, waits on the server.
    private static async Task<SqlConnection> LockJobsTableAsync()
    {
        var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "BEGIN TRANSACTION; ALTER TABLE backwave.jobs SET (LOCK_ESCALATION = TABLE);", connection);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task WaitUntilBlockedAsync(SqlConnection locker)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using var spid = new SqlCommand("SELECT @@SPID", locker);
        var lockerSession = Convert.ToInt16(await spid.ExecuteScalarAsync());
        await using var blocked = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @locker", probe);
        blocked.Parameters.AddWithValue("@locker", lockerSession);
        var deadline = DateTime.UtcNow + Timeout;
        while ((int)(await blocked.ExecuteScalarAsync())! == 0)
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
                ShouldListenTo = source => source.Name == SqlServerDiagnostics.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = Stopped.Add,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }
}
