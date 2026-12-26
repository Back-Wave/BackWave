using System.Transactions;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// A pooled session keeps every ALTER SESSION its last user ran, and the driver resets nothing when a session goes
/// back to the pool. Each test opens the app's connections from the same string as the store's, and the pool
/// holds <see cref="PoolSize"/> sessions, so an app that checks out all of them, sets its state and closes them
/// leaves that state on the session the pool hands the store next.
/// </summary>
[Collection("oracle")]
public sealed class OraclePooledSessionStateTests : IDisposable
{
    private const int PoolSize = 4;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly string SharedString = new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
    {
        MinPoolSize = 0,
        MaxPoolSize = PoolSize,
    }.ConnectionString;

    [Fact]
    public async Task AClaimOfQueueOrders_TakesNoJobOfQueueOrdersInLowerCase_WhenAnAppLeftItsPooledSessionsCaseInsensitive()
    {
        var store = await CreateStoreAsync(SharedString);
        var suffix = Guid.NewGuid().ToString("N");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job($"orders-{suffix}"), T0));
        await LeaveSessionsInTheAppPoolWithAsync("ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI");
        await AssertTheAppPoolKeptLinguisticComparisonAsync();

        Assert.Empty(await store.ClaimAsync(new ClaimRequest("w1", [$"Orders-{suffix}"], 1, Lease, T0)));
    }

    // Inside an ambient transaction the store's session enlists in it, and ODP.NET does not reset the session's
    // state for that either.
    [Fact]
    public async Task ACountOfQueueOrders_CountsNoJobOfQueueOrdersInLowerCase_InsideAnAmbientTransactionScope_WhenAnAppLeftItsPooledSessionsCaseInsensitive()
    {
        var store = await CreateStoreAsync(SharedString);
        var suffix = Guid.NewGuid().ToString("N");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job($"orders-{suffix}"), T0));
        await LeaveSessionsInTheAppPoolWithAsync("ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI");
        await AssertTheAppPoolKeptLinguisticComparisonAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        Assert.Equal(0, await store.CountMatchingJobsAsync(new JobQuery { Queue = $"Orders-{suffix}" }));
    }

    public void Dispose()
    {
        using var any = new OracleConnection(SharedString);
        OracleConnection.ClearPool(any);
    }

    private static async Task<OracleJobStore> CreateStoreAsync(string connectionString)
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        return new OracleJobStore(new OracleStoreOptions { ConnectionString = connectionString });
    }

    private static async Task<OracleConnection> OpenSharedAsync()
    {
        var connection = new OracleConnection(SharedString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task LeaveSessionsInTheAppPoolWithAsync(string alterSession)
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
            foreach (var connection in connections)
            {
                await using var alter = new OracleCommand(alterSession, connection);
                await alter.ExecuteNonQueryAsync();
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

    private static async Task AssertTheAppPoolKeptLinguisticComparisonAsync()
    {
        await using var reopened = await OpenSharedAsync();
        await using var read = new OracleCommand(
            "SELECT value FROM nls_session_parameters WHERE parameter = 'NLS_COMP'", reopened);
        Assert.True(
            (string?)await read.ExecuteScalarAsync() == "LINGUISTIC",
            "Precondition: a pooled session kept the NLS_COMP = LINGUISTIC that the app set on it.");
    }

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "pooled-session-state", "{}"u8.ToArray(), queue, T0);
}
