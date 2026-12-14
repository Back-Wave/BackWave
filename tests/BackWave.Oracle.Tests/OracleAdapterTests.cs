using BackWave.Core;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>Adapter behaviors beyond the Conformance Suite: schema versioning, first-write races, and migration.</summary>
[Collection("oracle")]
public sealed class OracleAdapterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job() => new(Guid.NewGuid(), "adapter-test", "{}"u8.ToArray(), "default", T0);

    [Fact]
    public async Task SchemaVersionMismatch_FailsLoudly_BeforeAnyOperation()
    {
        _ = await OracleTestDatabase.CreateFreshStoreAsync();
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();

        await using (var bump = connection.CreateCommand())
        {
            bump.CommandText = $"UPDATE backwave.schema_version SET version = {OracleMigrator.ExpectedSchemaVersion - 1}";
            await bump.ExecuteNonQueryAsync();
        }
        try
        {
            var skewed = new OracleJobStore(
                new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString });
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await skewed.EnqueueAsync(Job(), now: T0));
            Assert.Contains("schema version mismatch", exception.Message);
        }
        finally
        {
            await using var restore = connection.CreateCommand();
            restore.CommandText = $"UPDATE backwave.schema_version SET version = {OracleMigrator.ExpectedSchemaVersion}";
            await restore.ExecuteNonQueryAsync();
        }
    }

    // The N-1 window of a rolling upgrade: a node built for the previous schema meets the one the
    // upgraded nodes already stamped. Every migration is additive, so the older node keeps working.
    [Fact]
    public async Task SchemaVersionNewer_IsAccepted_SoAnOlderNodeSurvivesARollingUpgrade()
    {
        _ = await OracleTestDatabase.CreateFreshStoreAsync();
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();

        await using (var bump = connection.CreateCommand())
        {
            bump.CommandText = $"UPDATE backwave.schema_version SET version = {OracleMigrator.ExpectedSchemaVersion + 1}";
            await bump.ExecuteNonQueryAsync();
        }
        try
        {
            var older = new OracleJobStore(
                new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString });
            await older.EnqueueAsync(Job(), now: T0);
        }
        finally
        {
            await using var restore = connection.CreateCommand();
            restore.CommandText = $"UPDATE backwave.schema_version SET version = {OracleMigrator.ExpectedSchemaVersion}";
            await restore.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task PumpStatus_WithAStateAndTriggerThisVersionDoesNotDefine_ListsAsUnknownWithNoTrigger()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var workerId = $"adapter-test:{Guid.NewGuid():N}";
        await using (var connection = new OracleConnection(OracleTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.BindByName = true;
            insert.CommandText =
                """
                INSERT INTO backwave.pumps
                    (worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms)
                VALUES (:worker_id, 'default', 99, NULL, 'TriggerFromANewerVersion', :reported_at, 30000)
                """;
            insert.Parameters.Add(new OracleParameter("worker_id", OracleDbType.Varchar2) { Value = workerId });
            insert.Parameters.Add(new OracleParameter("reported_at", OracleDbType.TimeStampTZ) { Value = T0 });
            await insert.ExecuteNonQueryAsync();
        }

        var listed = Assert.Single(await store.ListPumpStatusesAsync(), s => s.WorkerId == workerId);

        Assert.Equal(PumpState.Unknown, listed.State);
        Assert.Null(listed.Trigger);
        Assert.Equal(T0, listed.ReportedAt);
    }

    [Fact]
    public async Task CreateFreshStore_ClearsThePumpStatusesAnEarlierTestWrote()
    {
        var earlier = await OracleTestDatabase.CreateFreshStoreAsync();
        await earlier.WritePumpStatusesAsync(
            [
                new PumpStatus
                {
                    WorkerId = $"adapter-test:{Guid.NewGuid():N}",
                    WorkerGroup = "default",
                    State = PumpState.Running,
                    ReportedAt = T0,
                    ReportInterval = TimeSpan.FromSeconds(30),
                },
            ],
            reapBefore: T0 - TimeSpan.FromHours(1),
            maxReap: 100);

        var fresh = await OracleTestDatabase.CreateFreshStoreAsync();

        Assert.Empty(await fresh.ListPumpStatusesAsync());
    }

    // A heartbeat covers every job the worker is executing, and a worker's pool has no ceiling, so the
    // renewed set can pass the 1,000-expression limit of one IN list on Oracle before 23ai (ORA-01795).
    // The AddIdList guard makes that limit hold on every Oracle version, so this fails before the fix on
    // the 23ai CI image too. 1,200 jobs trips it.
    [Fact]
    public async Task Heartbeat_RenewsMoreJobsThanOneInListHoldsExpressionsFor()
    {
        const int Jobs = 1_200;
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < Jobs; i++)
        {
            await store.EnqueueAsync(Job(), T0);
        }
        var held = new List<Guid>();
        while (held.Count < Jobs)
        {
            var claimed = await store.ClaimAsync(new ClaimRequest("w", ["default"], Jobs, TimeSpan.FromMinutes(5), T0));
            Assert.NotEmpty(claimed);
            held.AddRange(claimed.Select(job => job.JobId));
        }

        var results = await store.HeartbeatAsync("w", held, TimeSpan.FromMinutes(5), T0.AddSeconds(1));

        Assert.Equal(Jobs, results.Count);
        Assert.All(results, result => Assert.True(result.Renewed));
    }

    // A shutdown hand-back covers every job the worker still holds, and a worker's pool has no ceiling,
    // so the held set can pass the 1,000-expression limit of one IN list on Oracle before 23ai
    // (ORA-01795). The AddIdList guard makes that limit hold on every Oracle version, so this fails
    // before the fix on the 23ai CI image too. The hand-back's own writes and the parent lookup ride
    // JSON_TABLE; the list that trips is the transition recorder's MAX(ordinal) read and prune, which
    // bind one id per held job. Both dispositions run through it. 1,200 jobs trips it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelinquishLeases_HandsBackMoreJobsThanOneInListHoldsExpressionsFor(bool retries)
    {
        const int Jobs = 1_200;
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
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

    // One expiry sweep takes up to the Worker Group's MaxClaimBatch, which nothing caps, so the ended set
    // can pass the 1,000-expression limit of one IN list (ORA-01795). The sweep's writes ride JSON_TABLE;
    // the list that trips is the parent lookup, which bound one id per ended job. 1,200 jobs trips it.
    [Fact]
    public async Task ExpireLeases_EndsMoreJobsThanOneInListHoldsExpressionsFor()
    {
        const int Jobs = 1_200;
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < Jobs; i++)
        {
            await store.EnqueueAsync(Job(), T0);
        }
        var held = 0;
        while (held < Jobs)
        {
            var claimed = await store.ClaimAsync(new ClaimRequest("w", ["default"], Jobs, TimeSpan.FromSeconds(1), T0));
            Assert.NotEmpty(claimed);
            held += claimed.Count;
        }
        var disposition = new RetryPolicy { MaxAttempts = 1 }.ToDisposition();

        Assert.Equal(Jobs, await store.ExpireLeasesAsync(T0.AddSeconds(2), Jobs, ["default"], disposition));

        var counts = await store.CountJobsAsync();
        Assert.Equal(Jobs, counts.Single(c => c.Queue == "default" && c.State == JobState.DeadLettered).Count);
    }

    // A workflow's member set has no ceiling, so a graph read can pass the 1,000-expression limit of one
    // IN list on Oracle before 23ai (ORA-01795). The AddIdList guard makes that limit hold on every Oracle
    // version, so this fails before the fix on the 23ai CI image too. The enqueue inserts members one at
    // a time and succeeds; the list that trips is the tag hydration on the read, which binds one id per
    // member, so the workflow was written but could never be read back. 1,001 members trips it.
    [Fact]
    public async Task GetWorkflow_ReadsMoreMembersThanOneInListHoldsExpressionsFor()
    {
        const int Members = 1_001;
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var workflow = new WorkflowDefinition
        {
            WorkflowId = Guid.NewGuid(),
            Members = [.. Enumerable.Range(0, Members)
                .Select(i => Job() with { Tags = JobTags.Empty.WithTag("member", i.ToString()) })],
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(workflow, T0));

        var graph = await store.GetWorkflowAsync(workflow.WorkflowId);

        Assert.NotNull(graph);
        Assert.Equal(Members, graph.Members.Count);
        Assert.All(graph.Members, member => Assert.Single(member.Tags));
    }

    [Fact]
    public async Task ConcurrentFirstUpserts_OfTheSameSchedule_NeverCollide()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();

        // Eight nodes defining "the nightly sync" at startup, concurrently. The MERGE must converge on one
        // row rather than racing to a primary-key violation.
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await store.SetConcurrencyLimitAsync("racy-queue", 1, "op", T0))));

        // The limit holds: one slot, so a second claimer gets nothing.
        await store.EnqueueAsync(Job() with { Queue = "racy-queue" }, now: T0);
        await store.EnqueueAsync(Job() with { Queue = "racy-queue" }, now: T0);
        Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["racy-queue"], 32, TimeSpan.FromMinutes(1), T0)));
        Assert.Empty(await store.ClaimAsync(new ClaimRequest("w2", ["racy-queue"], 32, TimeSpan.FromMinutes(1), T0)));
    }

    [Fact]
    public async Task AutoMigrate_IsOptIn_AndExecutesTheCanonicalScripts()
    {
        _ = await OracleTestDatabase.CreateFreshStoreAsync(); // ensure the schema exists
        await DropCoreObjectsAsync();

        // Without opting in: a clear refusal, not a silently created schema.
        var bare = new OracleJobStore(
            new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await bare.EnqueueAsync(Job(), now: T0));
        Assert.Contains("schema not found", exception.Message);

        // Opted in: the same versioned scripts run (idempotently), then work proceeds.
        var migrating = new OracleJobStore(
            new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString, AutoMigrate = true });
        Assert.Equal(EnqueueResult.Ok, await migrating.EnqueueAsync(Job(), now: T0));
    }

    [Fact]
    public async Task EnqueueWorkflow_MemberWithDuplicateParents_CollapsesToOneEdge()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();

        // A member listing the same parent twice must collapse to one job_parents edge. Inserting it
        // twice raises ORA-00001 and rolls back the whole workflow; the parent set is a set, not a list.
        var parent = Job();
        var child = Job() with { Parents = [parent.JobId, parent.JobId] };
        var workflow = new WorkflowDefinition
        {
            WorkflowId = Guid.NewGuid(),
            Members = [parent, child],
        };

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(workflow, now: T0));
        Assert.Equal(1, await CountParentEdgesAsync(child.JobId));
        Assert.Equal(1, (await store.GetJobAsync(child.JobId))!.ParentsRemaining);
    }

    // Counts the live gating edges (job_parents rows) recorded for a child, straight from the table the
    // duplicate-parent bug double-inserted into.
    private static async Task<int> CountParentEdgesAsync(Guid childId)
    {
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM backwave.job_parents WHERE child_id = :child";
        command.Parameters.Add(new OracleParameter("child", OracleDbType.Raw) { Size = 16, Value = childId.ToByteArray() });
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("has-dash")]
    [InlineData("has.dot")]
    [InlineData("1leading_digit")]
    [InlineData("drop;table")]
    [InlineData("")]
    public void InvalidSchemaName_IsRejectedWhenTheStoreIsCreated(string schema)
    {
        var exception = Assert.Throws<ArgumentException>(() => new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            SchemaName = schema,
        }));
        Assert.Contains("valid Oracle schema name", exception.Message);
    }

    // Drops the version marker and the jobs graph so a bare store sees "schema not found" and an opted-in
    // store re-provisions. Each drop is guarded (swallows ORA-942 table-does-not-exist) so a re-run is safe;
    // the migrator recreates everything idempotently afterward.
    private static async Task DropCoreObjectsAsync()
    {
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var drop = connection.CreateCommand();
        drop.CommandText =
            """
            BEGIN
                FOR t IN (SELECT column_value AS name FROM TABLE(sys.odcivarchar2list(
                    'job_transitions', 'job_parents', 'job_tags', 'jobs', 'schedules',
                    'queue_limits', 'schema_version'))) LOOP
                    BEGIN
                        EXECUTE IMMEDIATE 'DROP TABLE backwave.' || t.name || ' CASCADE CONSTRAINTS';
                    EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF;
                    END;
                END LOOP;
            END;
            """;
        await drop.ExecuteNonQueryAsync();
    }
}
