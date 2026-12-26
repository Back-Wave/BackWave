using System.Transactions;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

[Collection("oracle")]
public sealed class OracleAmbientTransactionTests : IDisposable
{
    private const int PoolSize = 4;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string SharedString = new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
    {
        MinPoolSize = 0,
        MaxPoolSize = PoolSize,
    }.ConnectionString;

    [Fact]
    public async Task AStoreRead_ReturnsTheJob_InsideAScopeInWhichTheAppOpenedAndClosedAConnection()
    {
        var (store, jobId, _) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await AppQueryAsync();

        Assert.NotNull(await store.GetJobAsync(jobId));
    }

    [Fact]
    public async Task TheAppsOwnQuery_Runs_AfterAStoreReadInTheSameScope()
    {
        var (store, jobId, _) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        Assert.NotNull(await store.GetJobAsync(jobId));

        Assert.Equal(1, await AppQueryAsync());
    }

    [Fact]
    public async Task AStoreRead_FailsWithOra50130_InsideAScopeInWhichTheAppHoldsAConnectionOpen()
    {
        var (store, jobId, _) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using var held = new OracleConnection(SharedString);
        await held.OpenAsync();

        var thrown = await Assert.ThrowsAsync<NotSupportedException>(async () => await store.GetJobAsync(jobId));
        Assert.Contains("ORA-50130", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreReads_ReturnTheJob_InsideAScopeWithNoAppConnection()
    {
        var (store, jobId, _) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        Assert.NotNull(await store.GetJobAsync(jobId));
        Assert.NotNull(await store.GetJobAsync(jobId));
    }

    [Fact]
    public async Task AnEnqueue_FailsWithOra50006_InsideAScope()
    {
        var (store, _, queue) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await store.EnqueueAsync(Job(queue), T0));
        Assert.Contains("ORA-50006", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListCountAndWorkflowReads_Return_InsideAScopeInWhichTheAppOpenedAndClosedAConnection()
    {
        var (store, _, queue) = await CreateStoreWithAJobAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await AppQueryAsync();

        Assert.Single(await store.ListJobsAsync(new JobQuery { Queue = queue }));
        Assert.NotEmpty(await store.CountJobsAsync());
        Assert.Null(await store.GetWorkflowAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task ACountOfQueueOrders_CountsNoJobOfQueueOrdersInLowerCase_InsideAScopeInWhichTheAppOpenedAConnectionFromItsCaseInsensitivePool()
    {
        var (store, _, _) = await CreateStoreWithAJobAsync();
        var suffix = Guid.NewGuid().ToString("N");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job($"orders-{suffix}"), T0));
        await LeaveEverySessionOfTheAppPoolCaseInsensitiveAsync();

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await AppQueryAsync();

        Assert.Equal(0, await store.CountMatchingJobsAsync(new JobQuery { Queue = $"Orders-{suffix}" }));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("dynamic")]
    public async Task AStoreReadAndAnEnqueue_Succeed_InsideAScopeInWhichTheAppHoldsAConnectionOpen_WhenTheStringSetsEnlist(
        string enlist)
    {
        var appString = WithEnlist(enlist);
        var (store, jobId, queue) = await CreateStoreWithAJobAsync(appString);

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using var held = new OracleConnection(appString);
        await held.OpenAsync();

        Assert.NotNull(await store.GetJobAsync(jobId));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(queue), T0));
    }

    public void Dispose()
    {
        foreach (var appString in new[] { SharedString, WithEnlist("false"), WithEnlist("dynamic") })
        {
            using var any = new OracleConnection(appString);
            OracleConnection.ClearPool(any);
        }
    }

    private static string WithEnlist(string enlist)
        => new OracleConnectionStringBuilder(SharedString) { Enlist = enlist }.ConnectionString;

    private static async Task<(OracleJobStore Store, Guid JobId, string Queue)> CreateStoreWithAJobAsync(
        string? connectionString = null)
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = connectionString ?? SharedString });
        var queue = $"scope-{Guid.NewGuid():N}";
        var job = Job(queue);
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        return (store, job.JobId, queue);
    }

    private static async Task<int> AppQueryAsync()
    {
        await using var connection = new OracleConnection(SharedString);
        await connection.OpenAsync();
        await using var select = new OracleCommand("SELECT 1 FROM dual", connection);
        return Convert.ToInt32(await select.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task LeaveEverySessionOfTheAppPoolCaseInsensitiveAsync()
    {
        var connections = new List<OracleConnection>();
        try
        {
            for (var i = 0; i < PoolSize; i++)
            {
                var connection = new OracleConnection(SharedString);
                await connection.OpenAsync();
                connections.Add(connection);
                await using var alter = new OracleCommand(
                    "ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI", connection);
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

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "ambient-transaction", "{}"u8.ToArray(), queue, T0);
}
