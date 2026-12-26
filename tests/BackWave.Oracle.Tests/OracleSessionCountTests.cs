using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// An app and the store on one connection string share one ODP.NET pool, so a burst of store calls runs on the
/// sessions the app left idle and the database holds no more sessions than the pool's <c>Max Pool Size</c>. A
/// DBA sizes a profile limit such as <c>SESSIONS_PER_USER</c> for that one pool. The test runs as a user of its
/// own, so a count of that user's sessions counts only this pool and the holder of the queue lock.
/// </summary>
[Collection("oracle")]
public sealed class OracleSessionCountTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const string Schema = "bw_sessions";
    private const int PoolSize = 8;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string SharedString = new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
    {
        UserID = Schema,
        Password = OracleTestDatabase.SchemaPassword(Schema),
        MinPoolSize = 0,
        MaxPoolSize = PoolSize,
    }.ConnectionString;

    private static readonly string Unpooled = SharedString + ";Pooling=false";

    public Task InitializeAsync() => OracleTestDatabase.ResetUserAsync(Schema);

    public async Task DisposeAsync()
    {
        using (var any = new OracleConnection(SharedString))
        {
            OracleConnection.ClearPool(any);
        }
        await OracleTestDatabase.DropUserAsync(Schema);
    }

    [Fact]
    public async Task ABurstOfStoreClaims_RunsOnTheSessionsTheAppLeftIdle_WhenTheAppAndTheStoreShareAConnectionString()
    {
        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = SharedString, SchemaName = Schema, AutoMigrate = true });
        var queue = $"burst-{Guid.NewGuid():N}";
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "burst", "{}"u8.ToArray(), queue, T0), T0));
        await AnchorQueueLockAsync(queue);
        await OpenAndCloseEverySessionOfThePoolAsync();

        await using var holder = new OracleConnection(Unpooled);
        await holder.OpenAsync();
        await using var transaction = holder.BeginTransaction();
        await using (var lockQueue = new OracleCommand($"UPDATE {Schema}.queue_locks SET queue = queue WHERE queue = :p", holder))
        {
            lockQueue.Transaction = transaction;
            lockQueue.Parameters.Add("p", queue);
            Assert.Equal(1, await lockQueue.ExecuteNonQueryAsync());
        }
        var claims = Enumerable.Range(0, PoolSize)
            .Select(i => Task.Run(async () => await store.ClaimAsync(new ClaimRequest($"w{i}", [queue], 1, TimeSpan.FromMinutes(5), T0))))
            .ToArray();
        await OracleLockWaits.UntilBlockedByAsync(holder, claims);

        var sessions = await SessionsOfTheUserAsync();
        output.WriteLine($"{Schema} held {sessions} sessions while {PoolSize} store claims waited");

        await transaction.RollbackAsync();
        Assert.Single((await Task.WhenAll(claims)).SelectMany(claimed => claimed));
        Assert.True(
            sessions <= PoolSize + 1,
            $"{Schema} held {sessions} sessions while {PoolSize} store claims waited on the holder's lock. One pool of "
            + $"{PoolSize} and the holder account for {PoolSize + 1}. More means the store opened sessions beside the "
            + "ones the app left idle in the pool of their shared connection string.");
    }

    private static async Task OpenAndCloseEverySessionOfThePoolAsync()
    {
        var connections = new List<OracleConnection>();
        try
        {
            for (var i = 0; i < PoolSize; i++)
            {
                var connection = new OracleConnection(SharedString);
                await connection.OpenAsync();
                connections.Add(connection);
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private static async Task AnchorQueueLockAsync(string queue)
    {
        await using var connection = new OracleConnection(Unpooled);
        await connection.OpenAsync();
        await using var insert = new OracleCommand($"INSERT INTO {Schema}.queue_locks (queue) VALUES (:p)", connection);
        insert.Parameters.Add("p", queue);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task<int> SessionsOfTheUserAsync()
    {
        await using var admin = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await admin.OpenAsync();
        await using var count = new OracleCommand("SELECT COUNT(*) FROM v$session WHERE username = :u", admin);
        count.Parameters.Add("u", Schema.ToUpperInvariant());
        return Convert.ToInt32(await count.ExecuteScalarAsync());
    }
}
