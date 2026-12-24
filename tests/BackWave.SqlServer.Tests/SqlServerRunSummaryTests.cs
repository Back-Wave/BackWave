using System.Data;
using System.Data.SqlTypes;
using System.Xml.Linq;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The part of the SQL Server run summary store that the Conformance Suite cannot see: SQL Server ignores trailing
/// spaces in every string comparison, also under a BIN2 collation, so the agents of the dirty list and the attribute
/// filter of the list must still tell 'a' from 'a '. Its locks: a claim skips a row that another transaction holds
/// instead of waiting for it, a reconcile reads a run's index rows as they are once it holds the run's row, and a run
/// start in a SERIALIZABLE transaction locks no other run's row.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerRunSummaryTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheAgentsOfTheDirtyList_AndAnAttributeFilter_TellATrailingSpaceApart()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (plain, spaced) = (Guid.NewGuid(), Guid.NewGuid());
        await StartAsync(store, plain, "a", new RunAttribute("tenant", "acme"));
        await StartAsync(store, spaced, "a ", new RunAttribute("tenant", "acme "));

        Assert.Equal([plain], await DirtyAsync(store, "a"));
        Assert.Equal([spaced], await DirtyAsync(store, "a "));
        Assert.Equal([plain], await ListedAsync(store, new RunAttribute("tenant", "acme")));
        Assert.Equal([spaced], await ListedAsync(store, new RunAttribute("tenant", "acme ")));
        Assert.Equal(1, await store.CountRunSummariesAsync(new() { Attributes = [new RunAttribute("tenant", "acme")] }, 10));
    }

    [Fact]
    public async Task AClaim_SkipsARowThatAnotherTransactionHolds_WithoutWaiting_AndALaterClaimTakesIt()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (held, free) = (Guid.NewGuid(), Guid.NewGuid());
        await StartAsync(store, held, "triage", new RunAttribute("tenant", "acme"));
        await StartAsync(store, free, "triage", new RunAttribute("tenant", "acme"));

        await using (var holder = await SqlServerTestDatabase.OpenAsync())
        await using (var transaction = (SqlTransaction)await holder.BeginTransactionAsync())
        {
            await using var hold = new SqlCommand(
                "UPDATE backwave.agent_runs SET dirty_version = dirty_version + 1 WHERE run_id = @runId", holder, transaction);
            hold.Parameters.AddWithValue("runId", held);
            Assert.Equal(1, await hold.ExecuteNonQueryAsync());

            var claimed = await SqlServerLockWaits.WithoutWaitingOnAsync(holder, ClaimAsync(store, DateTimeOffset.MaxValue, T0.AddSeconds(1)));
            Assert.Equal([new DirtyRunSummary(free, "triage", 1, WalkFrom: null)], claimed);
            await transaction.RollbackAsync();
        }

        Assert.Equal([new DirtyRunSummary(held, "triage", 1, WalkFrom: null)], await ClaimAsync(store, T0.AddSeconds(1), T0.AddSeconds(2)));
    }

    [Fact]
    public async Task AReconcile_KeepsTheRowOfARunThatStartedWhileItsDeleteWaited()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        await using var caller = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await caller.BeginTransactionAsync();
        await StartAsync(store, runId, "triage", new RunAttribute("tenant", "acme"), transaction);

        var reconcile = store.ReconcileRunSummariesAsync(10, DateTimeOffset.UtcNow).AsTask();
        await SqlServerLockWaits.UntilBlockedByAsync(caller, reconcile);
        await transaction.CommitAsync();

        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await reconcile);
        Assert.Equal([runId], await ListedAsync(store, new RunAttribute("tenant", "acme")));
    }

    [Fact]
    public async Task AReconcile_LeavesOutAWorkflowNameLongerThanTheAgentColumn_AndAddsTheOtherRuns()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (named, longNamed) = (Guid.NewGuid(), Guid.NewGuid());
        await StartWithoutASummaryAsync(store, named, "triage");
        await StartWithoutASummaryAsync(store, longNamed, new string('n', 451));

        Assert.Equal(new RunSummaryReconcileResult(0, 1, 0), await store.ReconcileRunSummariesAsync(10, DateTimeOffset.UtcNow));
        var row = Assert.Single(await store.ListRunSummariesAsync(new()));
        Assert.Equal((named, "triage"), (row.Summary.RunId, row.Summary.Agent));
    }

    [Fact]
    public async Task ARunStartInASerializableTransaction_LeavesTheNextRunsRowFree()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        // next is the row after started in the primary key, which is in SQL Server's uniqueidentifier order.
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        Array.Sort(ids, static (x, y) => new SqlGuid(x).CompareTo(new SqlGuid(y)));
        var (started, next) = (ids[0], ids[1]);
        await StartAsync(store, next, "triage", new RunAttribute("tenant", "acme"));

        await using var caller = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await caller.BeginTransactionAsync(IsolationLevel.Serializable);
        await StartAsync(store, started, "triage", new RunAttribute("tenant", "acme"), transaction);
        var refreshed = new RunSummaryValues { RunId = next, Segment = next, Agent = "triage", Version = 1, Status = 1, StartedAt = T0 };
        Assert.True(Assert.Single(await SqlServerLockWaits.WithoutWaitingOnAsync(
            caller, store.WriteRunSummariesAsync([new RunSummaryWrite(refreshed, 1, null, WalkFrom: null)], T0.AddMinutes(1)).AsTask())));
        await transaction.CommitAsync();

        var rows = await store.ListRunSummariesAsync(new());
        Assert.Equal(refreshed, Assert.Single(rows, row => row.Summary.RunId == next).Summary);
        Assert.Contains(rows, row => row.Summary.RunId == started);
    }

    [Fact]
    public async Task AParentAndTenantCount_ReadsTheChildren_NotTheTenant()
    {
        var database = await SqlServerTestDatabase.CreateFreshDatabaseAsync("backwave_test_plans");
        var store = new SqlServerJobStore(new SqlServerStoreOptions { ConnectionString = database });
        var parent = await SeedTenantWithChildrenAsync(database);
        RunSummaryFilter children = new() { ParentRunId = parent, Attributes = [new("tenant", "beta")] };
        (string Shape, (string Sql, SqlParameter[] Parameters) Statement, long Limit)[] shapes =
        [
            ("count", SqlServerJobStore.CountStatement(children), 10_001),
            ("grouped count", SqlServerJobStore.GroupCountStatement(children), 100_001),
            ("grouped count, no limit", SqlServerJobStore.GroupCountStatement(children), long.MaxValue),
        ];

        Assert.Equal(TenantChildren, await store.CountRunSummariesAsync(children, 10_001));
        Assert.Equal(TenantChildren, (await store.CountRunSummaryGroupsAsync(children, 100_001)).Sum(group => group.Count));
        foreach (var (shape, statement, limit) in shapes)
        {
            var plan = await ActualPlanAsync(database, statement.Sql, statement.Parameters, limit);
            output.WriteLine($"-- {shape}{Environment.NewLine}{plan}{Environment.NewLine}");
            var read = RowsRead(plan);
            Assert.True(
                read <= 4 * AllChildren,
                $"The {shape} of a parent's {AllChildren} children read {read} rows of agent_runs and agent_run_attributes.");
        }
    }

    private const int TenantChildren = 12;

    private const int AllChildren = 14;

    private static async Task<Guid> SeedTenantWithChildrenAsync(string database)
    {
        var parent = Guid.NewGuid();
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync();
        await using var seed = new SqlCommand(
            $"""
             CREATE TABLE #runs (i int NOT NULL PRIMARY KEY, id uniqueidentifier NOT NULL);
             INSERT INTO #runs (i, id)
             SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), NEWID() FROM sys.all_columns a CROSS JOIN sys.all_columns b;
             INSERT INTO backwave.workflows (workflow_id, name, created_at) SELECT id, N'agent', SYSDATETIMEOFFSET() FROM #runs;
             INSERT INTO backwave.agent_run_attributes ([key], [value], workflow_id)
             SELECT N'$run', LOWER(CONVERT(nvarchar(36), id)), id FROM #runs
             UNION ALL
             SELECT N'tenant', CASE WHEN i % 6 = 0 THEN N'acme' ELSE N'beta' END, id FROM #runs;
             INSERT INTO backwave.agent_runs (
                 run_id, segment_id, agent, version, parent_run_id, status, attention, node_executions, started_at,
                 dirty_version, clean_version, refreshed_at)
             SELECT id, id, N'agent', 1,
                    CASE WHEN i <= {AllChildren} THEN @parent
                         WHEN i % 10 = 0 THEN CAST(HASHBYTES('MD5', CONCAT('parent', i % 1000)) AS uniqueidentifier) END,
                    i % 5, 0, 3, {T0.UtcTicks} + CAST(i AS bigint) * 10000000, 1, 1, {T0.UtcTicks}
             FROM #runs;
             DROP TABLE #runs;
             UPDATE STATISTICS backwave.workflows WITH FULLSCAN;
             UPDATE STATISTICS backwave.agent_run_attributes WITH FULLSCAN;
             UPDATE STATISTICS backwave.agent_runs WITH FULLSCAN;
             """,
            connection)
        {
            CommandTimeout = 300,
        };
        seed.Parameters.Add("parent", SqlDbType.UniqueIdentifier).Value = parent;
        await seed.ExecuteNonQueryAsync();
        return parent;
    }

    private static async Task<XDocument> ActualPlanAsync(string database, string sql, SqlParameter[] parameters, long limit)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON", connection))
        {
            await on.ExecuteNonQueryAsync();
        }
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange([.. parameters.Select(parameter => (SqlParameter)((ICloneable)parameter).Clone())]);
        command.Parameters.Add("limit", SqlDbType.BigInt).Value = limit;
        XDocument? plan = null;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                while (await reader.ReadAsync())
                {
                    if (isPlan)
                    {
                        plan = XDocument.Parse(reader.GetString(0));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }
        await using (var off = new SqlCommand("SET STATISTICS XML OFF", connection))
        {
            await off.ExecuteNonQueryAsync();
        }
        return plan ?? throw new InvalidOperationException("SQL Server returned no actual plan.");
    }

    private static long RowsRead(XDocument plan)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        long read = 0;
        foreach (var relOp in plan.Descendants(ns + "RelOp"))
        {
            var table = relOp.Elements()
                .Where(element => element.Name == ns + "IndexScan" || element.Name == ns + "TableScan")
                .Elements(ns + "Object")
                .Select(element => (string?)element.Attribute("Table"))
                .FirstOrDefault();
            if (table is not ("[agent_runs]" or "[agent_run_attributes]"))
            {
                continue;
            }
            read += relOp.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").Sum(thread => Math.Max(
                (long?)thread.Attribute("ActualRowsRead") ?? 0, (long?)thread.Attribute("ActualRows") ?? 0));
        }
        return read;
    }

    private static Task<IReadOnlyList<DirtyRunSummary>> ClaimAsync(SqlServerJobStore store, DateTimeOffset refreshedBefore, DateTimeOffset now)
        => store.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = refreshedBefore, StaleBefore = T0 }, now).AsTask();

    private static async Task StartAsync(
        SqlServerJobStore store, Guid runId, string agent, RunAttribute attribute, SqlTransaction? transaction = null)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D")), attribute],
            summary: new RunSummaryValues { RunId = runId, Segment = runId, Agent = agent, Version = 1, Status = 0, StartedAt = T0 },
            transaction: transaction));

    private static async Task StartWithoutASummaryAsync(SqlServerJobStore store, Guid runId, string name)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition
            {
                WorkflowId = runId, Name = name, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)],
            },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));

    private static async Task<Guid[]> DirtyAsync(SqlServerJobStore store, string agent)
        => [.. (await store.ClaimDirtyRunSummariesAsync(new() { Agents = [agent], RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = T0 }, T0))
            .Select(row => row.RunId)];

    private static async Task<Guid[]> ListedAsync(SqlServerJobStore store, RunAttribute attribute)
        => [.. (await store.ListRunSummariesAsync(new() { Filter = new() { Attributes = [attribute] } })).Select(row => row.Summary.RunId)];
}
