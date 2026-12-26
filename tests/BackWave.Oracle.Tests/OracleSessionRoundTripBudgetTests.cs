using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

[Collection("oracle")]
public sealed class OracleSessionRoundTripBudgetTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const string Schema = "bw_trips";
    private const int Samples = 3;
    private const int MaxAttempts = 3;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly string SchemaConnectionString =
        new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
        {
            UserID = Schema,
            Password = OracleTestDatabase.SchemaPassword(Schema),
            MinPoolSize = 0,
            MaxPoolSize = 1,
        }.ConnectionString;

    public Task InitializeAsync() => OracleTestDatabase.ResetUserAsync(Schema);

    // Closes the store's idle sessions so the DROP USER does not wait on them. It does not kill them, because the
    // Oracle 19c image refuses ALTER SYSTEM DISCONNECT SESSION.
    public async Task DisposeAsync()
    {
        OracleConnection.ClearAllPools();
        await OracleTestDatabase.DropUserAsync(Schema);
    }

    [Fact]
    public Task A_job_read_costs_its_budget_of_round_trips()
        => AssertBudgetAsync("GetJobAsync of a missing job", budget: 1, setUp: null,
            (store, _) => store.GetJobAsync(Guid.NewGuid()).AsTask());

    [Fact]
    public Task An_enqueue_costs_its_budget_of_round_trips()
        => AssertBudgetAsync("EnqueueAsync of one untagged job", budget: 3, setUp: null,
            (store, queue) => store.EnqueueAsync(Job(queue), T0).AsTask());

    [Fact]
    public Task A_claim_of_one_job_costs_its_budget_of_round_trips()
        => AssertBudgetAsync("ClaimAsync of one job (cold caches)", budget: 9,
            setUp: async (store, queue) =>
            {
                await ClaimFromAnotherStoreAsync(queue);
                await store.EnqueueAsync(Job(queue), T0);
            },
            (store, queue) => store.ClaimAsync(new ClaimRequest("w1", [queue], 1, Lease, T0)).AsTask(),
            budgetOn19c: 8);

    [Fact]
    public Task A_claim_of_an_empty_queue_costs_its_budget_of_round_trips()
        => AssertBudgetAsync("ClaimAsync of an empty queue (cold caches)", budget: 5,
            setUp: (_, queue) => ClaimFromAnotherStoreAsync(queue),
            (store, queue) => store.ClaimAsync(new ClaimRequest("w1", [queue], 1, Lease, T0)).AsTask());

    private static Task ClaimFromAnotherStoreAsync(string queue)
        => NewStore().ClaimAsync(new ClaimRequest("w0", [queue], 1, Lease, T0)).AsTask();

    private async Task AssertBudgetAsync(
        string operation, long budget, Func<OracleJobStore, string, Task>? setUp, Func<OracleJobStore, string, Task> call,
        long? budgetOn19c = null)
    {
        await using var meter = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await meter.OpenAsync();
        if (budgetOn19c is { } on19c && meter.ServerVersion.StartsWith("19.", StringComparison.Ordinal))
        {
            budget = on19c;
        }
        var spent = new List<long>();
        for (var sample = 0; sample < Samples; sample++)
        {
            long? trips = null;
            for (var attempt = 0; attempt < MaxAttempts && trips is null; attempt++)
            {
                var store = NewStore();
                var queue = $"trips-{Guid.NewGuid():N}";
                await MigrateAndWarmThePooledSessionAsync(store);
                if (setUp is not null)
                {
                    await setUp(store, queue);
                }

                var before = await RoundTripsAsync(meter);
                await call(store, queue);
                var after = await RoundTripsAsync(meter);
                if (after.Sessions == before.Sessions)
                {
                    trips = after.Trips - before.Trips;
                }
            }
            Assert.True(trips is not null, $"{operation}: the store's sessions changed during each of {MaxAttempts} attempts.");
            spent.Add(trips!.Value);
        }

        output.WriteLine($"{operation}: {string.Join(", ", spent)} round trips (budget {budget})");
        Assert.True(
            spent.All(trips => trips == budget),
            $"{operation} cost {string.Join(", ", spent)} round trips over {Samples} samples. The budget is {budget}. " +
            "A count that rose is a round trip every such call now pays. A count that fell is a win: record it here.");
    }

    private static OracleJobStore NewStore() => new(new OracleStoreOptions
    {
        ConnectionString = SchemaConnectionString,
        SchemaName = Schema,
        AutoMigrate = true,
    });

    private static Task MigrateAndWarmThePooledSessionAsync(OracleJobStore store) => store.GetJobAsync(Guid.NewGuid()).AsTask();

    private static async Task<(long Trips, string Sessions)> RoundTripsAsync(OracleConnection meter)
    {
        await using var command = meter.CreateCommand();
        command.CommandText =
            """
            SELECT NVL(SUM(st.value), 0),
                   LISTAGG(s.sid || '.' || s.serial#, ',') WITHIN GROUP (ORDER BY s.sid, s.serial#)
            FROM   v$sesstat st
                   JOIN v$statname sn ON sn.statistic# = st.statistic#
                   JOIN v$session s ON s.sid = st.sid
            WHERE  sn.name = 'SQL*Net roundtrips to/from client'
            AND    s.username = :schema
            """;
        command.Parameters.Add(new OracleParameter("schema", Schema.ToUpperInvariant()));
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (Convert.ToInt64(reader.GetValue(0)), reader.IsDBNull(1) ? string.Empty : reader.GetString(1));
    }

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "trips", "{}"u8.ToArray(), queue, T0);
}
