using BackWave.Core;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>Adapter behaviors beyond the Conformance Suite: schema versioning and migration.</summary>
[Collection("sqlserver")]
public sealed class SqlServerAdapterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job() => new(Guid.NewGuid(), "adapter-test", "{}"u8.ToArray(), "default", T0);

    [Fact]
    public async Task SchemaVersionMismatch_FailsLoudly_BeforeAnyOperation()
    {
        _ = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();

        await using (var bump = new SqlCommand(
            $"UPDATE backwave.schema_version SET version = {SqlServerMigrator.ExpectedSchemaVersion - 1}", connection))
        {
            await bump.ExecuteNonQueryAsync();
        }
        try
        {
            var skewed = new SqlServerJobStore(
                new SqlServerStoreOptions { ConnectionString = SqlServerTestDatabase.ConnectionString });
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await skewed.EnqueueAsync(Job(), now: T0));
            Assert.Contains("schema version mismatch", exception.Message);
        }
        finally
        {
            await using var restore = new SqlCommand(
                $"UPDATE backwave.schema_version SET version = {SqlServerMigrator.ExpectedSchemaVersion}", connection);
            await restore.ExecuteNonQueryAsync();
        }
    }

    // The N-1 window of a rolling upgrade: a node built for the previous schema meets the one the
    // upgraded nodes already stamped. Every migration is additive, so the older node keeps working.
    [Fact]
    public async Task SchemaVersionNewer_IsAccepted_SoAnOlderNodeSurvivesARollingUpgrade()
    {
        _ = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();

        await using (var bump = new SqlCommand(
            $"UPDATE backwave.schema_version SET version = {SqlServerMigrator.ExpectedSchemaVersion + 1}", connection))
        {
            await bump.ExecuteNonQueryAsync();
        }
        try
        {
            var older = new SqlServerJobStore(
                new SqlServerStoreOptions { ConnectionString = SqlServerTestDatabase.ConnectionString });
            await older.EnqueueAsync(Job(), now: T0);
        }
        finally
        {
            await using var restore = new SqlCommand(
                $"UPDATE backwave.schema_version SET version = {SqlServerMigrator.ExpectedSchemaVersion}", connection);
            await restore.ExecuteNonQueryAsync();
        }
    }

    // One expiry sweep takes up to the Worker Group's MaxClaimBatch, which nothing caps, so the
    // lapsed set can pass the 2,100-parameter limit of one SQL Server statement. A per-row list hit it
    // at 700 ended rows (three parameters each) and at 1,050 retried rows (two each). Each case runs
    // at its old limit or above it.
    [Theory]
    [InlineData(700, false)]
    [InlineData(2_000, false)]
    [InlineData(1_050, true)]
    [InlineData(2_200, true)]
    public async Task ExpireLeases_SweepsMoreJobsThanOneStatementHasParametersFor(int jobs, bool retries)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < jobs; i++)
        {
            await store.EnqueueAsync(Job(), T0);
        }
        var held = 0;
        while (held < jobs)
        {
            var claimed = await store.ClaimAsync(new ClaimRequest("w", ["default"], jobs, TimeSpan.FromSeconds(1), T0));
            Assert.NotEmpty(claimed);
            held += claimed.Count;
        }
        var disposition = new RetryPolicy { MaxAttempts = retries ? 5 : 1 }.ToDisposition();

        Assert.Equal(jobs, await store.ExpireLeasesAsync(T0.AddSeconds(2), jobs, ["default"], disposition));

        var expected = retries ? JobState.Scheduled : JobState.DeadLettered;
        var counts = await store.CountJobsAsync();
        Assert.Equal(jobs, counts.Single(c => c.Queue == "default" && c.State == expected).Count);
    }

    // A shutdown hand-back covers every job the worker still holds, and a worker's pool has no ceiling,
    // so the held set can pass the 2,100-parameter limit of one SQL Server statement. Both dispositions
    // run: the retry rung takes one parameter per id, and the dead-letter rung takes two plus the
    // parent lookup. 2,200 jobs trips every per-id list. The heartbeat carries the same set every tick.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelinquishLeases_HandsBackMoreJobsThanOneStatementHasParametersFor(bool retries)
    {
        const int Jobs = 2_200;
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < Jobs; i++)
        {
            await store.EnqueueAsync(Job(), T0);
        }
        var held = 0;
        while (held < Jobs)
        {
            var claimed = await store.ClaimAsync(new ClaimRequest("w", ["default"], Jobs, TimeSpan.FromMinutes(5), T0));
            Assert.NotEmpty(claimed);
            held += claimed.Count;
        }
        var disposition = new RetryPolicy { MaxAttempts = retries ? 5 : 1 }.ToDisposition();

        Assert.Equal(Jobs, await store.RelinquishLeasesAsync("w", T0.AddSeconds(1), disposition));

        var expected = retries ? JobState.Scheduled : JobState.DeadLettered;
        var counts = await store.CountJobsAsync();
        Assert.Equal(Jobs, counts.Single(c => c.Queue == "default" && c.State == expected).Count);
    }

    [Fact]
    public async Task Heartbeat_RenewsMoreJobsThanOneStatementHasParametersFor()
    {
        const int Jobs = 2_200;
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < Jobs; i++)
        {
            await store.EnqueueAsync(Job(), T0);
        }
        var held = new List<Guid>();
        while (held.Count < Jobs)
        {
            var claimed = await store.ClaimAsync(new ClaimRequest("w", ["default"], Jobs, TimeSpan.FromMinutes(5), T0));
            Assert.NotEmpty(claimed);
            held.AddRange(claimed.Select(j => j.JobId));
        }

        var results = await store.HeartbeatAsync("w", held, TimeSpan.FromMinutes(5), T0.AddSeconds(1));

        Assert.Equal(Jobs, results.Count);
        Assert.All(results, r => Assert.True(r.Renewed));
    }

    [Fact]
    public async Task ConcurrentFirstUpserts_OfTheSameSchedule_NeverCollide()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();

        // Eight nodes defining "the nightly sync" at startup, concurrently. The HOLDLOCK
        // range only serializes them inside a transaction — autocommit raced to a PK
        // violation here.
        var schedule = new ScheduleRecord
        {
            ScheduleId = "racy-upsert",
            Cron = CronExpression.Parse("0 3 * * *").Canonical,
            WireName = "adapter-test",
            Payload = "{}"u8.ToArray(),
            Queue = "default",
            Cursor = T0,
        };
        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await store.UpsertScheduleAsync(schedule))));

        Assert.Single(await store.ListSchedulesAsync());
    }

    [Fact]
    public async Task ConcurrentFirstLimitWrites_OfTheSameQueue_NeverCollide()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await store.SetConcurrencyLimitAsync("racy-queue", 1, "op", T0))));

        // The limit holds: one slot, so a second claimer gets nothing.
        await store.EnqueueAsync(Job() with { Queue = "racy-queue" }, now: T0);
        await store.EnqueueAsync(Job() with { Queue = "racy-queue" }, now: T0);
        Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["racy-queue"], 32, TimeSpan.FromMinutes(1), T0)));
        Assert.Empty(await store.ClaimAsync(new ClaimRequest("w2", ["racy-queue"], 32, TimeSpan.FromMinutes(1), T0)));
    }

    [Fact]
    public async Task APumpStatusANewerVersionWrote_IsListedWithAnUnknownStateAndNoTrigger()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO backwave.pumps
                (worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms)
            VALUES (N'newer-host:g:1', N'g', 99, NULL, N'TriggerFromTheFuture', @at, 30000)
            """,
            connection))
        {
            insert.Parameters.AddWithValue("at", T0);
            await insert.ExecuteNonQueryAsync();
        }

        var status = Assert.Single(await store.ListPumpStatusesAsync());

        Assert.Equal("newer-host:g:1", status.WorkerId);
        Assert.Equal(PumpState.Unknown, status.State);
        Assert.Null(status.Trigger);
        Assert.Equal(T0, status.ReportedAt);
        Assert.Equal(TimeSpan.FromSeconds(30), status.ReportInterval);
    }

    [Fact]
    public async Task AutoMigrate_IsOptIn_AndExecutesTheCanonicalScripts()
    {
        _ = await SqlServerTestDatabase.CreateFreshStoreAsync(); // ensure the database exists
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using (var drop = new SqlCommand(
            """
            DROP TABLE IF EXISTS backwave.job_transitions;
            DROP TABLE IF EXISTS backwave.job_parents;
            DROP TABLE IF EXISTS backwave.job_tags;
            DROP TABLE IF EXISTS backwave.jobs;
            DROP TABLE IF EXISTS backwave.schedules;
            DROP TABLE IF EXISTS backwave.queue_limits;
            DROP TABLE IF EXISTS backwave.schema_version;
            """,
            connection))
        {
            await drop.ExecuteNonQueryAsync();
        }

        // Without opting in: a clear refusal, not a silently created schema.
        var bare = new SqlServerJobStore(
            new SqlServerStoreOptions { ConnectionString = SqlServerTestDatabase.ConnectionString });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await bare.EnqueueAsync(Job(), now: T0));
        Assert.Contains("schema not found", exception.Message);

        // Opted in: the same versioned scripts run, then work proceeds.
        var migrating = new SqlServerJobStore(
            new SqlServerStoreOptions { ConnectionString = SqlServerTestDatabase.ConnectionString, AutoMigrate = true });
        Assert.Equal(EnqueueResult.Ok, await migrating.EnqueueAsync(Job(), now: T0));
    }
}
