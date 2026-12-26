using System.Diagnostics;
using System.Text.Json;
using BackWave.Storage;
using Npgsql;
using Xunit.Abstractions;

namespace BackWave.Postgres.Tests;

[Collection("postgres")]
public sealed class PostgresRunSummaryTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A node of the release before this schema writes a summary with no budget hold columns in its statement. It keeps
    // working on this schema, and it leaves the hold a later node wrote as it was.
    [Fact]
    public async Task AWriteOfTheReleaseBeforeTheBudgetHoldColumns_StillWrites_AndLeavesTheHoldItDoesNotName()
    {
        const string Schema = "bw_run_summary_hold_upgrade";
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        await using var store = new PostgresJobStore(new PostgresStoreOptions { ConnectionString = PostgresTestDatabase.ConnectionString, SchemaName = Schema });
        var (run, segment) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(
            dataSource,
            $"""
            INSERT INTO {Schema}.agent_runs (run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version, refreshed_at)
            VALUES ('{run}', '{segment}', 'refunder', 1, 0, 0, 0, {T0.UtcTicks}, 1, 0, 0)
            """);
        var hold = new RunSummaryBudgetHold
        {
            Effect = "payments.refund", ScopeKey = "$run", ScopeValue = run.ToString("D"), Unit = "cents", Bound = 4_000, Since = T0.AddSeconds(5),
        };
        var held = new RunSummaryValues
        {
            RunId = run, Segment = segment, Agent = "refunder", Version = 1, Status = 2, WaitReason = 5, WaitingSince = T0.AddSeconds(5), Attention = true,
            NodeExecutions = 1, StartedAt = T0, BudgetHold = hold,
        };
        Assert.Equal([true], await store.WriteRunSummariesAsync([new RunSummaryWrite(held, 1, null, null)], T0.AddSeconds(6)));

        // The SET list of the release before, which names no budget hold column.
        await ExecuteAsync(
            dataSource,
            $"""
            UPDATE {Schema}.agent_runs s SET
                segment_id = '{segment}', agent = 'refunder', version = 1, principal = NULL, subject = NULL,
                parent_run_id = NULL, status = 2, wait_reason = 1, waiting_since = {T0.AddSeconds(9).UtcTicks},
                attention = 1, failure_reason = NULL, node_executions = 2,
                started_at = {T0.UtcTicks}, ended_at = NULL, clean_version = 2, refreshed_at = {T0.AddSeconds(10).UtcTicks},
                stale_from = NULL, walk_from = NULL
            WHERE s.run_id = '{run}'
            """);

        var row = Assert.Single(await store.ListRunSummariesAsync(new RunSummaryQuery { Filter = new() { Agent = "refunder" } }));
        Assert.Equal(held with { WaitReason = 1, WaitingSince = T0.AddSeconds(9), NodeExecutions = 2 }, row.Summary);
    }

    [Fact]
    public async Task TheV9Migration_BackfillsOneDirtyRowPerExistingRun_FromItsNewestNamedSegment_AndARerunBackfillsNothing()
    {
        const string Schema = "bw_run_summary_backfill";
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        var rewriter = new SchemaRewriter(Schema);
        var assembly = typeof(PostgresMigrator).Assembly;
        foreach (var script in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Take(7))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(script)!);
            await ExecuteAsync(dataSource, rewriter.Rewrite(await reader.ReadToEndAsync()));
        }
        Assert.Equal(7, await ScalarAsync<int>(dataSource, $"SELECT version FROM {Schema}.schema_version"));

        var (run, later, laterEmpty, laterNull) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (unnamed, empty, notARun, plain) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(
            dataSource,
            $"""
            INSERT INTO {Schema}.workflows (workflow_id, name, created_at) VALUES
                ('{run}', 'triage', '2026-01-01T00:00:00Z'), ('{later}', 'triage', '2026-01-01T00:01:00.1234567Z'),
                ('{laterEmpty}', '', '2026-01-01T00:05:00Z'), ('{laterNull}', NULL, '2026-01-01T00:06:00Z'),
                ('{unnamed}', NULL, '2026-01-01T00:02:00Z'), ('{empty}', '', '2026-01-01T00:02:30Z'),
                ('{notARun}', 'other', '2026-01-01T00:03:00Z'), ('{plain}', 'plain', '2026-01-01T00:04:00Z');
            INSERT INTO {Schema}.agent_run_attributes (key, value, workflow_id) VALUES
                ('$run', '{run}', '{run}'), ('tenant', 'acme', '{run}'), ('$run', '{run}', '{later}'),
                ('$run', '{run}', '{laterEmpty}'), ('$run', '{run}', '{laterNull}'),
                ('$run', '{unnamed}', '{unnamed}'), ('$run', '{empty}', '{empty}'),
                ('$run', 'not-a-run-id', '{notARun}'), ('tenant', 'acme', '{plain}');
            """);

        await PostgresMigrator.MigrateAsync(dataSource, Schema);

        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await ScalarAsync<int>(dataSource, $"SELECT version FROM {Schema}.schema_version"));
        // The created_at microseconds survive as ticks; Postgres keeps no finer instant.
        Assert.Equal(
            [$"{run} segment {later} agent 'triage' started {T0.AddMinutes(1).AddTicks(1_234_570).UtcTicks} dirty 1 clean 0 refreshed 0 live"],
            await BackfilledRowsAsync(dataSource, Schema));

        await using var store = new PostgresJobStore(new PostgresStoreOptions { ConnectionString = PostgresTestDatabase.ConnectionString, SchemaName = Schema });
        Assert.Equal(
            [run],
            (await store.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue }, T0))
                .Select(row => row.RunId));
        var claimed = await BackfilledRowsAsync(dataSource, Schema);
        var started = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = started, Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new(RunAttribute.RunKey, started.ToString("D"))]));

        await PostgresMigrator.MigrateAsync(dataSource, Schema, coordinate: false);

        Assert.Equal(claimed.Order(StringComparer.Ordinal), (await BackfilledRowsAsync(dataSource, Schema)).Order(StringComparer.Ordinal));
        await ExecuteAsync(dataSource, $"DROP SCHEMA {Schema} CASCADE");
    }

    [Fact]
    public async Task ARunStartInTheCallersTransaction_ThatRollsBackOrFaults_LeavesNoRow_AndTheCallersOtherWritesCommit()
    {
        const string Schema = "bw_run_summary_fault";
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        await using var store = new PostgresJobStore(new PostgresStoreOptions { ConnectionString = PostgresTestDatabase.ConnectionString, SchemaName = Schema });
        var otherJob = new NewJob(Guid.NewGuid(), "other", "{}"u8.ToArray(), "default", T0);
        await using var connection = await dataSource.OpenConnectionAsync();

        var rolledBack = Guid.NewGuid();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(store, rolledBack, transaction));
            await transaction.RollbackAsync();
        }
        Assert.Equal(0L, await ScalarAsync<long>(dataSource, $"SELECT count(*) FROM {Schema}.agent_runs"));

        await ExecuteAsync(
            dataSource,
            $"""
            CREATE FUNCTION {Schema}.planted_fault() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'planted'; END $$;
            CREATE TRIGGER planted_fault BEFORE INSERT ON {Schema}.agent_runs FOR EACH ROW EXECUTE FUNCTION {Schema}.planted_fault();
            """);
        var faulted = Guid.NewGuid();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var fault = await Assert.ThrowsAsync<PostgresException>(async () => await StartAsync(store, faulted, transaction));
            Assert.Equal("planted", fault.MessageText);
            Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(otherJob, T0, transaction));
            await transaction.CommitAsync();
        }

        Assert.Null(await store.GetWorkflowAsync(faulted));
        Assert.Empty(await store.GetRunAttributesAsync(faulted));
        Assert.NotNull(await store.GetJobAsync(otherJob.JobId));
        Assert.Equal(0L, await ScalarAsync<long>(dataSource, $"SELECT count(*) FROM {Schema}.agent_runs"));
        await ExecuteAsync(dataSource, $"DROP SCHEMA {Schema} CASCADE");
    }

    [Fact]
    public async Task ARunStartInTheCallersTransaction_WhoseRollbackToItsSavepointFails_ThrowsTheStartsOwnFault()
    {
        const string Schema = "bw_run_summary_rollback_fault";
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The hook releases the start's savepoint before it faults, so the rollback to the savepoint fails as well.
        await using var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
            SchemaName = Schema,
            FaultHook = async (name, cancellationToken) =>
            {
                if (name == "workflow-apply")
                {
                    await using var release = new NpgsqlCommand("RELEASE SAVEPOINT run_start", connection, transaction);
                    await release.ExecuteNonQueryAsync(cancellationToken);
                    throw new InvalidOperationException("planted");
                }
            },
        });

        var fault = await Assert.ThrowsAnyAsync<Exception>(async () => await StartAsync(store, Guid.NewGuid(), transaction));

        Assert.Equal((typeof(InvalidOperationException), "planted"), (fault.GetType(), fault.Message));
        await transaction.RollbackAsync();
        await ExecuteAsync(dataSource, $"DROP SCHEMA {Schema} CASCADE");
    }

    [Fact]
    public async Task EveryListShape_ReadsAnIndexOfTheSummaries_NotTheWholeTable()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await SeedAsync(dataSource, rows: 20_000);
        var parent = await ScalarAsync<Guid>(dataSource, "SELECT parent_run_id FROM backwave.agent_runs WHERE parent_run_id IS NOT NULL LIMIT 1");
        var cursor = new RunSummaryCursor(T0.AddSeconds(15_000), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        (string Shape, PostgresJobStore.SummaryStatement Statement)[] shapes =
        [
            ("no filter", PostgresJobStore.ListStatement(new() { Limit = 50 }, 50)),
            ("no filter, after a cursor", PostgresJobStore.ListStatement(new() { After = cursor, Limit = 50 }, 50)),
            ("status", PostgresJobStore.ListStatement(new() { Filter = new() { Status = 2 }, After = cursor, Limit = 50 }, 50)),
            ("wait reason", PostgresJobStore.ListStatement(new() { Filter = new() { WaitReason = 1 }, After = cursor, Limit = 50 }, 50)),
            ("status and wait reason", PostgresJobStore.ListStatement(new() { Filter = new() { Status = 2, WaitReason = 1 }, Limit = 50 }, 50)),
            ("agent", PostgresJobStore.ListStatement(new() { Filter = new() { Agent = "agent-7" }, After = cursor, Limit = 50 }, 50)),
            ("attention", PostgresJobStore.ListStatement(new() { Filter = new() { Attention = true }, After = cursor, Limit = 50 }, 50)),
            ("parent run", PostgresJobStore.ListStatement(new() { Filter = new() { ParentRunId = parent }, Limit = 50 }, 50)),
            ("one attribute", PostgresJobStore.ListStatement(new() { Filter = new() { Attributes = [new("tenant", "t-42")] }, Limit = 50 }, 50)),
            ("one attribute, after a cursor", PostgresJobStore.ListStatement(
                new() { Filter = new() { Attributes = [new("tenant", "t-42")] }, After = cursor, Limit = 50 }, 50)),
            ("one common attribute", PostgresJobStore.ListStatement(new() { Filter = new() { Attributes = [new("region", "r-3")] }, Limit = 50 }, 50)),
            ("count, one attribute", PostgresJobStore.CountStatement(new() { Attributes = [new("tenant", "t-42")] }, 10_001)),
            ("count, one common attribute", PostgresJobStore.CountStatement(new() { Attributes = [new("region", "r-3")] }, 10_001)),
            ("count, two attributes", PostgresJobStore.CountStatement(new() { Attributes = [new("region", "r-3"), new("tenant", "t-43")] }, 10_001)),
            ("grouped count, agent", PostgresJobStore.GroupCountStatement(new() { Agent = "agent-7" }, 100_001)),
            ("grouped count, one attribute", PostgresJobStore.GroupCountStatement(new() { Attributes = [new("tenant", "t-42")] }, 100_001)),
            ("grouped count, one common attribute", PostgresJobStore.GroupCountStatement(new() { Attributes = [new("region", "r-3")] }, 100_001)),
            ("grouped count, agent and attribute", PostgresJobStore.GroupCountStatement(
                new() { Agent = "agent-7", Attributes = [new("tenant", "t-42")] }, 100_001)),
            ("claim", PostgresJobStore.ClaimStatement(
                new() { RefreshedBefore = T0.AddSeconds(15_000), StaleBefore = T0.AddSeconds(10_000), Limit = 25 }, 25, T0.AddSeconds(20_000))),
            ("claim, agents", PostgresJobStore.ClaimStatement(
                new() { RefreshedBefore = T0.AddSeconds(15_000), StaleBefore = T0.AddSeconds(10_000), Agents = ["agent-1", "agent-2"], Limit = 25 },
                25, T0.AddSeconds(20_000))),
        ];

        var scans = new List<string>();
        foreach (var (shape, statement) in shapes)
        {
            var (text, json) = await ExplainAsync(dataSource, statement);
            output.WriteLine($"-- {shape}{Environment.NewLine}{text}{Environment.NewLine}");
            if (SequentialScansOfTheSummaries(JsonDocument.Parse(json).RootElement).Any())
            {
                scans.Add(shape);
            }
        }
        Assert.True(scans.Count == 0, $"These shapes read agent_runs by a sequential scan: {string.Join(", ", scans)}.");
    }

    [Fact]
    public async Task AParentAndTenantCount_ReadsTheChildren_NotTheTenant()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        var parent = await SeedTenantWithChildrenAsync(dataSource);
        RunSummaryFilter children = new() { ParentRunId = parent, Attributes = [new("tenant", "beta")] };
        (string Shape, PostgresJobStore.SummaryStatement Statement)[] shapes =
        [
            ("count", PostgresJobStore.CountStatement(children, 10_001)),
            ("grouped count", PostgresJobStore.GroupCountStatement(children, 100_001)),
            ("grouped count, no limit", PostgresJobStore.GroupCountStatement(children, long.MaxValue)),
        ];

        Assert.Equal(TenantChildren, await store.CountRunSummariesAsync(children, 10_001));
        Assert.Equal(TenantChildren, (await store.CountRunSummaryGroupsAsync(children, 100_001)).Sum(group => group.Count));
        foreach (var (shape, statement) in shapes)
        {
            var (text, json) = await ExplainAsync(dataSource, statement, analyze: true);
            output.WriteLine($"-- {shape}{Environment.NewLine}{text}{Environment.NewLine}");
            var read = RowsRead(JsonDocument.Parse(json).RootElement);
            Assert.True(
                read <= 4 * AllChildren,
                $"The {shape} of a parent's {AllChildren} children read {read} rows of agent_runs and agent_run_attributes.");
        }
    }

    private const int TenantChildren = 12;

    private const int AllChildren = 14;

    private static async Task<Guid> SeedTenantWithChildrenAsync(NpgsqlDataSource dataSource)
    {
        var parent = Guid.NewGuid();
        await ExecuteAsync(
            dataSource,
            $"""
            INSERT INTO backwave.workflows (workflow_id, name, created_at)
            SELECT md5('run' || i)::uuid, 'agent', '2026-01-01T00:00:00Z'::timestamptz FROM generate_series(1, 60000) AS i;
            INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
            SELECT '$run', md5('run' || i)::uuid::text, md5('run' || i)::uuid FROM generate_series(1, 60000) AS i
            UNION ALL
            SELECT 'tenant', CASE WHEN i % 6 = 0 THEN 'acme' ELSE 'beta' END, md5('run' || i)::uuid FROM generate_series(1, 60000) AS i;
            INSERT INTO backwave.agent_runs (
                run_id, segment_id, agent, version, parent_run_id, status, attention, node_executions, started_at,
                dirty_version, clean_version, refreshed_at)
            SELECT md5('run' || i)::uuid, md5('run' || i)::uuid, 'agent', 1,
                   CASE WHEN i <= {AllChildren} THEN '{parent}'::uuid WHEN i % 10 = 0 THEN md5('parent' || (i % 1000))::uuid END,
                   i % 5, 0, 3, {T0.UtcTicks} + i::bigint * 10000000, 1, 1, {T0.UtcTicks}
            FROM generate_series(1, 60000) AS i;
            ANALYZE backwave.workflows;
            ANALYZE backwave.agent_run_attributes;
            ANALYZE backwave.agent_runs;
            """);
        return parent;
    }

    private static long RowsRead(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            return node.EnumerateArray().Sum(RowsRead);
        }
        if (node.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }
        long here = 0;
        if (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() is "agent_runs" or "agent_run_attributes")
        {
            var perLoop = node.GetProperty("Actual Rows").GetInt64()
                + (node.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetInt64() : 0);
            here = perLoop * node.GetProperty("Actual Loops").GetInt64();
        }
        return here + node.EnumerateObject().Sum(property => RowsRead(property.Value));
    }

    [Fact]
    public async Task AClaim_ReadsOnlyItsPage_WhenEveryRowSharesOneRefreshTime()
    {
        const string Schema = "bw_run_summary_dirty_ties";
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        await ExecuteAsync(
            dataSource,
            $"""
            INSERT INTO {Schema}.agent_runs (
                run_id, segment_id, agent, version, status, attention, node_executions, started_at, ended_at, dirty_version, clean_version,
                refreshed_at, stale_from)
            SELECT md5('run' || i)::uuid, md5('run' || i)::uuid, 'agent-' || (i % 20), 0, 0, 0, 0, 0,
                   CASE WHEN i % 2 = 1 AND i % 40 <> 1 THEN 1 END, CASE WHEN i % 2 = 0 THEN 1 ELSE 0 END, 0, 0, 0
            FROM generate_series(1, 40000) AS i;
            ANALYZE {Schema}.agent_runs;
            """);
        var rewriter = new SchemaRewriter(Schema);
        (string Shape, PostgresJobStore.SummaryStatement Statement)[] shapes =
        [
            ("claim", PostgresJobStore.ClaimStatement(new() { RefreshedBefore = T0, StaleBefore = T0, Limit = 100 }, 100, T0)),
            ("claim, agents", PostgresJobStore.ClaimStatement(
                new() { RefreshedBefore = T0, StaleBefore = T0, Agents = ["agent-1", "agent-2"], Limit = 100 }, 100, T0)),
            ("claim, stale group", PostgresJobStore.ClaimStatement(new() { RefreshedBefore = DateTimeOffset.MinValue, StaleBefore = T0, Limit = 100 }, 100, T0)),
        ];

        foreach (var (shape, statement) in shapes)
        {
            var (text, json) = await ExplainAsync(dataSource, statement with { Sql = rewriter.Rewrite(statement.Sql) }, analyze: true);
            output.WriteLine($"-- {shape}{Environment.NewLine}{text}{Environment.NewLine}");
            var scans = ScansOfTheSummaries(JsonDocument.Parse(json).RootElement).ToList();
            Assert.All(scans, scan => Assert.Equal("Index Scan", scan.GetProperty("Node Type").GetString()));
            var read = scans.Sum(scan => scan.GetProperty("Actual Rows").GetInt64());
            Assert.True(read <= 101, $"The {shape} read {read} summary rows for a page of at most 100 and its update.");
        }
        await ExecuteAsync(dataSource, $"DROP SCHEMA {Schema} CASCADE");
    }

    [Fact]
    public async Task AClaim_SkipsARowThatAnotherTransactionHolds_InsteadOfWaitingForIt()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        var (held, free) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(store, held, transaction: null));
        Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(store, free, transaction: null));
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM backwave.agent_runs WHERE run_id = @runId FOR UPDATE", connection, holder))
        {
            hold.Parameters.AddWithValue("runId", held);
            await hold.ExecuteNonQueryAsync();
        }
        DirtyRunSummaryQuery everyDirtyRow = new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue };

        var claimed = await store.ClaimDirtyRunSummariesAsync(everyDirtyRow, T0.AddMinutes(1)).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([free], claimed.Select(row => row.RunId));
        await holder.RollbackAsync();
        Assert.Equal([held, free], (await store.ClaimDirtyRunSummariesAsync(everyDirtyRow, T0.AddMinutes(2))).Select(row => row.RunId));
    }

    [Theory]
    [InlineData("mark")]
    [InlineData("write")]
    public async Task AMarkAndAWriteOfSeveralRuns_LockTheirRowsInRunIdOrder(string call)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        Guid[] ids = [.. Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).OrderDescending()];
        foreach (var id in ids)
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(store, id, transaction: null));
        }
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM backwave.agent_runs WHERE run_id = @runId FOR UPDATE", connection, holder))
        {
            hold.Parameters.AddWithValue("runId", ids.Min());
            await hold.ExecuteNonQueryAsync();
        }

        var locking = call == "mark"
            ? store.MarkRunsDirtyAsync(ids).AsTask()
            : store.WriteRunSummariesAsync([.. ids.Select(id => new RunSummaryWrite(Summary(id), 1, null, null))], T0).AsTask();
        var waiting = Stopwatch.StartNew();
        while (await ScalarAsync<long>(
            dataSource, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%agent_runs%' AND pid <> pg_backend_pid()") == 0)
        {
            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(10), $"The {call} did not wait for the held row.");
            Assert.False(locking.IsCompleted, $"The {call} did not wait for the held row.");
            await Task.Delay(10);
        }
        await using var free = dataSource.CreateCommand("SELECT count(*) FROM (SELECT 1 FROM backwave.agent_runs WHERE run_id = ANY(@ids) FOR UPDATE SKIP LOCKED) AS f");
        free.Parameters.AddWithValue("ids", ids);

        Assert.Equal(ids.Length - 1, (long)(await free.ExecuteScalarAsync())!);
        await holder.RollbackAsync();
        await locking.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Task<WorkflowEnqueueResult> StartAsync(PostgresJobStore store, Guid runId, NpgsqlTransaction? transaction)
        => store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new(RunAttribute.RunKey, runId.ToString("D"))],
            summary: Summary(runId), transaction: transaction).AsTask();

    private static RunSummaryValues Summary(Guid runId) => new() { RunId = runId, Segment = runId, Agent = "triage", Version = 1, Status = 0, StartedAt = T0 };

    // A tenant holds 20 runs; at 200, a hundredth of this table, the planner lists them by reading the whole table into
    // a hash join instead, which at this size costs less.
    private static async Task SeedAsync(NpgsqlDataSource dataSource, int rows)
    {
        await ExecuteAsync(
            dataSource,
            $"""
            INSERT INTO backwave.workflows (workflow_id, name, created_at)
            SELECT md5('run' || i)::uuid, 'agent-' || (i % 20), '2026-01-01T00:00:00Z'::timestamptz FROM generate_series(1, {rows}) AS i;
            INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
            SELECT '$run', md5('run' || i)::uuid::text, md5('run' || i)::uuid FROM generate_series(1, {rows}) AS i
            UNION ALL
            SELECT 'tenant', 't-' || (i % 1000), md5('run' || i)::uuid FROM generate_series(1, {rows}) AS i
            UNION ALL
            SELECT 'region', 'r-' || (i % 10), md5('run' || i)::uuid FROM generate_series(1, {rows}) AS i;
            INSERT INTO backwave.agent_runs (
                run_id, segment_id, agent, version, principal, subject, parent_run_id, status, wait_reason, waiting_since,
                attention, failure_reason, node_executions, started_at, ended_at, dirty_version, clean_version, refreshed_at, stale_from)
            SELECT md5('run' || i)::uuid, md5('run' || i)::uuid, 'agent-' || (i % 20), 1, 'alice', NULL,
                   CASE WHEN i % 10 = 0 THEN md5('parent' || (i % 100))::uuid END,
                   i % 5, CASE WHEN i % 400 = 2 THEN 1 + (i / 400) % 3 END, NULL,
                   CASE WHEN i % 97 = 0 THEN 1 ELSE 0 END, NULL, 3,
                   {T0.UtcTicks} + (i * 3 / 4)::bigint * 10000000,
                   CASE WHEN i % 20 <> 0 THEN {T0.UtcTicks} + i::bigint * 10000000 + 600000000 END,
                   CASE WHEN i % 200 = 0 THEN 2 ELSE 1 END, 1,
                   {T0.UtcTicks} + i::bigint * 10000000,
                   CASE WHEN i % 3 <> 0 THEN {T0.UtcTicks} + i::bigint * 10000000 END
            FROM generate_series(1, {rows}) AS i;
            ANALYZE backwave.workflows;
            ANALYZE backwave.agent_run_attributes;
            ANALYZE backwave.agent_runs;
            """);
    }

    private static async Task<(string Text, string Json)> ExplainAsync(
        NpgsqlDataSource dataSource, PostgresJobStore.SummaryStatement statement, bool analyze = false)
    {
        async Task<string> PlanAsync(string options)
        {
            options = analyze ? "ANALYZE, " + options : options;
            await using var command = dataSource.CreateCommand($"EXPLAIN ({options}) {statement.Sql}");
            command.Parameters.AddRange(statement.Parameters.Select(p => p.Clone()).ToArray());
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
            return string.Join(Environment.NewLine, lines);
        }
        return (await PlanAsync("FORMAT TEXT"), await PlanAsync("FORMAT JSON"));
    }

    private static IEnumerable<JsonElement> SequentialScansOfTheSummaries(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            return node.EnumerateArray().SelectMany(SequentialScansOfTheSummaries);
        }
        if (node.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        var here = node.TryGetProperty("Node Type", out var type) && type.GetString() == "Seq Scan"
            && node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "agent_runs"
            ? [node]
            : Array.Empty<JsonElement>();
        return here.Concat(node.EnumerateObject().SelectMany(property => SequentialScansOfTheSummaries(property.Value)));
    }

    private static IEnumerable<JsonElement> ScansOfTheSummaries(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            return node.EnumerateArray().SelectMany(ScansOfTheSummaries);
        }
        if (node.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        var here = node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "agent_runs"
            && node.GetProperty("Node Type").GetString()!.EndsWith("Scan", StringComparison.Ordinal)
            ? [node]
            : Array.Empty<JsonElement>();
        return here.Concat(node.EnumerateObject().SelectMany(property => ScansOfTheSummaries(property.Value)));
    }

    private static async Task<List<string>> BackfilledRowsAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT run_id, segment_id, agent, version, status, attention, node_executions, started_at, dirty_version, clean_version,
                   refreshed_at, ended_at IS NULL
            FROM {schema}.agent_runs
            """);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            Assert.Equal((0, 0, (short)0, 0), (reader.GetInt32(3), reader.GetInt32(4), reader.GetInt16(5), reader.GetInt32(6)));
            rows.Add(
                $"{reader.GetGuid(0)} segment {reader.GetGuid(1)} agent '{reader.GetString(2)}' started {reader.GetInt64(7)} "
                + $"dirty {reader.GetInt64(8)} clean {reader.GetInt64(9)} refreshed {reader.GetInt64(10)} {(reader.GetBoolean(11) ? "live" : "ended")}");
        }
        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
