using System.Globalization;
using System.Transactions;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// ODP.NET logs a new pool on with the language and territory of the .NET culture that is current when the pool is
/// created, so in a German culture every session sorts by NLS_SORT = GERMAN without any ALTER SESSION.
/// </summary>
[Collection("oracle")]
public sealed class OracleSessionNlsTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly List<string> _pools = [];

    public static TheoryData<string> AppSessionSettings => ["LINGUISTIC BINARY_CI", "de-DE culture"];

    [Theory]
    [MemberData(nameof(AppSessionSettings))]
    public async Task TheAppsSession_KeepsItsNlsSettings_AfterAStoreReadOutsideAScopeAndInsideOne(string settings)
    {
        var appString = NewPoolString(maxPoolSize: 1);
        var store = await CreateStoreAsync(appString);
        await GiveTheAppPoolAsync(appString, settings);
        var suffix = Guid.NewGuid().ToString("N");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job($"orders-{suffix}"), T0));
        var before = await AppNlsAsync(appString);
        Assert.True(before is "LINGUISTIC/BINARY_CI" or "BINARY/GERMAN", $"Precondition: the app's session has {before}.");

        Assert.Equal(0, await store.CountMatchingJobsAsync(new JobQuery { Queue = $"Orders-{suffix}" }));
        Assert.Equal(before, await AppNlsAsync(appString));

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(before, await AppNlsAsync(appString));
            Assert.Equal(0, await store.CountMatchingJobsAsync(new JobQuery { Queue = $"Orders-{suffix}" }));
            Assert.Equal(before, await AppNlsAsync(appString));
        }

        Assert.Equal(before, await AppNlsAsync(appString));
    }

    [Fact]
    public async Task TheStore_ListsQueuesAndCountsInBinaryOrder_WhenItsSessionsLogOnInAGermanCulture()
    {
        var appString = NewPoolString(maxPoolSize: 2);
        await OracleTestDatabase.CreateFreshStoreAsync();
        var suffix = Guid.NewGuid().ToString("N");
        string[] binaryOrder = [$"B-{suffix}", $"a-{suffix}", $"z-{suffix}"];

        var store = await InCultureAsync("de-DE", async () =>
        {
            var created = new OracleJobStore(new OracleStoreOptions { ConnectionString = appString });
            foreach (var queue in binaryOrder.Reverse())
            {
                Assert.Equal(EnqueueResult.Ok, await created.EnqueueAsync(Job(queue), T0));
                await created.SetConcurrencyLimitAsync(queue, 5, "nls-test", T0);
            }
            return created;
        });
        Assert.Equal("BINARY/GERMAN", await AppNlsAsync(appString));

        Assert.Equal(
            binaryOrder,
            (await store.ListQueueSettingsAsync()).Select(s => s.Queue).Where(q => q.EndsWith(suffix, StringComparison.Ordinal)));
        Assert.Equal(
            binaryOrder,
            (await store.CountJobsAsync()).Select(c => c.Queue).Where(q => q.EndsWith(suffix, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheStore_KeepsTextThatDiffersInCaseApart_OnASessionThatComparesCaseInsensitively()
    {
        var appString = NewPoolString(maxPoolSize: 1);
        var store = await CreateStoreAsync(appString);
        var suffix = Guid.NewGuid().ToString("N");
        var (upper, lower) = ($"Orders-{suffix}", $"orders-{suffix}");
        var (upperKey, lowerKey) = ($"Env{suffix}", $"env{suffix}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(upper) with { Tags = JobTags.Empty.WithTag(upperKey, "Prod") }, T0));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(lower) with { Tags = JobTags.Empty.WithTag(upperKey, "prod") }, T0));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(lower) with { Tags = JobTags.Empty.WithTag(lowerKey, "prod") }, T0));
        Assert.Equal([("Prod", 1), ("prod", 1)], (await store.FacetAsync(upperKey)).Select(f => (f.Value, f.Count)));
        Assert.Equal(
            [("Prod", 1), ("prod", 1)],
            (await store.FacetAsync(upperKey, new JobQuery { WireName = "session-nls" })).Select(f => (f.Value, f.Count)));
        await AlterAsync(appString, "ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI");
        Assert.Equal("LINGUISTIC/BINARY_CI", await AppNlsAsync(appString));

        Assert.Equal(1, await store.CountMatchingJobsAsync(new JobQuery { Queue = upper }));
        Assert.Equal(
            [(upper, 1), (lower, 2)],
            (await store.CountJobsAsync()).Where(c => c.Queue.EndsWith(suffix, StringComparison.Ordinal)).Select(c => (c.Queue, c.Count)));
        Assert.Equal([("Prod", 1), ("prod", 1)], (await store.FacetAsync(upperKey)).Select(f => (f.Value, f.Count)));
        Assert.Equal(
            [("Prod", 1), ("prod", 1)],
            (await store.FacetAsync(upperKey, new JobQuery { WireName = "session-nls" })).Select(f => (f.Value, f.Count)));
        Assert.Equal(
            [upperKey, lowerKey],
            (await store.SuggestTagsAsync(new TagSuggestQuery { Prefix = upperKey })).Select(s => s.Key));
        Assert.Equal(
            ["Prod", "prod"],
            (await store.SuggestTagsAsync(new TagSuggestQuery { Key = upperKey })).Select(s => s.Value));
    }

    [Theory]
    [MemberData(nameof(AppSessionSettings))]
    public async Task TheObserverLag_CountsOnlyTheExactWireAndQueue_OnTheAppsSession(string settings)
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        var appString = NewPoolString(maxPoolSize: 1);
        await GiveTheAppPoolAsync(appString, settings);
        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = appString });
        var binaryString = NewPoolString(maxPoolSize: 1);
        var binary = new OracleJobStore(new OracleStoreOptions { ConnectionString = binaryString });
        var suffix = Guid.NewGuid().ToString("N");
        var (upper, lower) = ($"Orders-{suffix}", $"orders-{suffix}");
        var (upperWire, lowerWire) = ($"Wire-{suffix}", $"wire-{suffix}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(upper) with { WireName = upperWire }, T0));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(lower) with { WireName = lowerWire }, T0));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(lower) with { WireName = lowerWire }, T0.AddMinutes(1)));
        var before = await AppNlsAsync(appString);
        Assert.True(before is "LINGUISTIC/BINARY_CI" or "BINARY/GERMAN", $"Precondition: the app's session has {before}.");
        Assert.Equal("BINARY/BINARY", await AppNlsAsync(binaryString));

        ObserverLagRequest[] requests =
        [
            new("lag-nls", Enum.GetValues<JobState>(), upperWire, null),
            new("lag-nls", Enum.GetValues<JobState>(), lowerWire, null),
            new("lag-nls", Enum.GetValues<JobState>(), null, upper),
            new("lag-nls", Enum.GetValues<JobState>(), null, lower),
            new("lag-nls", Enum.GetValues<JobState>(), upperWire, upper),
        ];
        foreach (var request in requests)
        {
            var expected = await binary.GetObserverLagAsync(request);
            Assert.True(expected.Pending > 0, $"Precondition: {request.WireName ?? request.Queue} has a backlog.");
            Assert.Equal(expected, await store.GetObserverLagAsync(request));
        }
        Assert.Equal(before, await AppNlsAsync(appString));
    }

    public void Dispose()
    {
        foreach (var pool in _pools)
        {
            using var any = new OracleConnection(pool);
            OracleConnection.ClearPool(any);
        }
    }

    private string NewPoolString(int maxPoolSize)
    {
        var pool = new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
        {
            MinPoolSize = 0,
            MaxPoolSize = maxPoolSize,
            ConnectionLifeTime = 1000 + _pools.Count + Random.Shared.Next(1, 1_000_000),
        }.ConnectionString;
        _pools.Add(pool);
        return pool;
    }

    private static async Task<OracleJobStore> CreateStoreAsync(string connectionString)
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        return new OracleJobStore(new OracleStoreOptions { ConnectionString = connectionString });
    }

    private static Task GiveTheAppPoolAsync(string appString, string settings) => settings switch
    {
        "LINGUISTIC BINARY_CI" => AlterAsync(appString, "ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI"),
        _ => InCultureAsync("de-DE", async () =>
        {
            await using var connection = new OracleConnection(appString);
            await connection.OpenAsync();
            return true;
        }),
    };

    private static async Task AlterAsync(string appString, string alterSession)
    {
        await using var connection = new OracleConnection(appString);
        await connection.OpenAsync();
        await using var alter = new OracleCommand(alterSession, connection);
        await alter.ExecuteNonQueryAsync();
    }

    private static async Task<T> InCultureAsync<T>(string culture, Func<Task<T>> body)
    {
        var (current, currentUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            return await body();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (current, currentUi);
        }
    }

    private static async Task<string> AppNlsAsync(string connectionString)
    {
        await using var connection = new OracleConnection(connectionString);
        await connection.OpenAsync();
        await using var read = new OracleCommand(
            "SELECT LISTAGG(value, '/') WITHIN GROUP (ORDER BY parameter) FROM nls_session_parameters "
            + "WHERE parameter IN ('NLS_COMP', 'NLS_SORT')",
            connection);
        return (string)(await read.ExecuteScalarAsync())!;
    }

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "session-nls", "{}"u8.ToArray(), queue, T0);
}
