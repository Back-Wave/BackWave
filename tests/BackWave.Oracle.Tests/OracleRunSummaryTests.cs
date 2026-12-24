using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Xunit.Abstractions;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The part of the Oracle run summary store that the Conformance Suite cannot see: Oracle stores '' as NULL, so a
/// summary's empty principal, subject, and failure reason must still read back empty, and a null one null. A claim
/// skips a row that another transaction holds instead of waiting for it, and a reconcile does not cut a workflow name
/// down to the agent column.
/// </summary>
[Collection("oracle")]
public sealed class OracleRunSummaryTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AnEmptyText_ReadsBackEmpty_AndANullOneNull()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (empty, absent) = (Guid.NewGuid(), Guid.NewGuid());
        var emptyTexts = await StartAsync(store, empty, text: "");
        var noTexts = await StartAsync(store, absent, text: null);

        var rows = await store.ListRunSummariesAsync(new());
        Assert.Equal(emptyTexts, Assert.Single(rows, row => row.Summary.RunId == empty).Summary);
        Assert.Equal(noTexts, Assert.Single(rows, row => row.Summary.RunId == absent).Summary);

        var rewritten = emptyTexts with { Principal = null, Subject = "", FailureReason = null };
        Assert.True(Assert.Single(await store.WriteRunSummariesAsync([new RunSummaryWrite(rewritten, 1, null, WalkFrom: null)], T0.AddMinutes(1))));
        Assert.Equal(rewritten, Assert.Single(await store.ListRunSummariesAsync(new()), row => row.Summary.RunId == empty).Summary);
    }

    [Fact]
    public async Task AClaim_SkipsARowThatAnotherTransactionHolds_WithoutWaiting_AndALaterClaimTakesIt()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (held, free) = (Guid.NewGuid(), Guid.NewGuid());
        await StartAsync(store, held, text: null);
        await StartAsync(store, free, text: null);

        await using (var holder = await OracleTestDatabase.OpenAsync())
        await using (var transaction = (OracleTransaction)await holder.BeginTransactionAsync())
        {
            await using var hold = new OracleCommand(
                "UPDATE backwave.agent_runs SET dirty_version = dirty_version + 1 WHERE run_id = :runId", holder)
            {
                BindByName = true,
                Transaction = transaction,
            };
            hold.Parameters.Add(new OracleParameter("runId", OracleDbType.Raw) { Value = held.ToByteArray() });
            Assert.Equal(1, await hold.ExecuteNonQueryAsync());

            Assert.Equal(
                [new DirtyRunSummary(free, "triage", 1, WalkFrom: null)], await ClaimAsync(store, DateTimeOffset.MaxValue, T0.AddSeconds(1)).WaitAsync(NoWait));
            await transaction.RollbackAsync();
        }

        Assert.Equal([new DirtyRunSummary(held, "triage", 1, WalkFrom: null)], await ClaimAsync(store, T0.AddSeconds(1), T0.AddSeconds(2)));
    }

    [Fact]
    public async Task AReconcile_LeavesOutAWorkflowNameLongerThanTheAgentColumn_AndAddsTheOtherRuns()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (named, longNamed) = (Guid.NewGuid(), Guid.NewGuid());
        await StartWithoutASummaryAsync(store, named, "triage");
        await StartWithoutASummaryAsync(store, longNamed, new string('n', 1001));

        Assert.Equal(new RunSummaryReconcileResult(0, 1, 0), await store.ReconcileRunSummariesAsync(10, DateTimeOffset.UtcNow));
        var row = Assert.Single(await store.ListRunSummariesAsync(new()));
        Assert.Equal((named, "triage"), (row.Summary.RunId, row.Summary.Agent));
    }

    [Fact]
    public async Task AParentAndTenantCount_ReadsTheChildren_NotTheTenant()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var parent = await SeedTenantWithChildrenAsync();
        RunSummaryFilter children = new() { ParentRunId = parent, Attributes = [new("tenant", "beta")] };
        (string Shape, (string Sql, OracleParameter[] Parameters) Statement, long Limit)[] shapes =
        [
            ("count", OracleJobStore.CountStatement(children), 10_001),
            ("grouped count", OracleJobStore.GroupCountStatement(children), 100_001),
            ("grouped count, no limit", OracleJobStore.GroupCountStatement(children), long.MaxValue),
        ];

        Assert.Equal(TenantChildren, await store.CountRunSummariesAsync(children, 10_001));
        Assert.Equal(TenantChildren, (await store.CountRunSummaryGroupsAsync(children, 100_001)).Sum(group => group.Count));
        foreach (var (shape, statement, limit) in shapes)
        {
            var plan = await ActualPlanAsync(statement.Sql, statement.Parameters, limit);
            output.WriteLine($"-- {shape}{Environment.NewLine}{string.Join(Environment.NewLine, plan.Select(step => step.Text))}{Environment.NewLine}");
            var read = plan.Where(step => step.Table is "AGENT_RUNS" or "AGENT_RUN_ATTRIBUTES").Sum(step => step.Rows);
            Assert.True(
                read <= 4 * AllChildren,
                $"The {shape} of a parent's {AllChildren} children read {read} rows of agent_runs and agent_run_attributes.");
            Assert.DoesNotContain(plan, step => step.Text.TrimStart().StartsWith("TABLE ACCESS FULL", StringComparison.Ordinal));
        }
    }

    private const int TenantChildren = 12;

    private const int AllChildren = 14;

    private static async Task<Guid> SeedTenantWithChildrenAsync()
    {
        var parent = Guid.NewGuid();
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var seed = new OracleCommand(
            $$"""
              BEGIN
                  INSERT INTO backwave.workflows (workflow_id, name, created_at)
                  SELECT HEXTORAW(LPAD(TO_CHAR(LEVEL, 'FMXXXXXXXX'), 32, '0')), 'agent', SYSTIMESTAMP FROM dual CONNECT BY LEVEL <= 60000;
                  INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
                  SELECT '$run', LOWER(RAWTOHEX(workflow_id)), workflow_id FROM backwave.workflows;
                  INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
                  SELECT 'tenant', CASE WHEN MOD(LEVEL, 6) = 0 THEN 'acme' ELSE 'beta' END,
                         HEXTORAW(LPAD(TO_CHAR(LEVEL, 'FMXXXXXXXX'), 32, '0'))
                  FROM dual CONNECT BY LEVEL <= 60000;
                  INSERT INTO backwave.agent_runs (
                      run_id, segment_id, agent, version, parent_run_id, status, attention, node_executions, started_at,
                      dirty_version, clean_version, refreshed_at)
                  SELECT HEXTORAW(LPAD(TO_CHAR(LEVEL, 'FMXXXXXXXX'), 32, '0')), HEXTORAW(LPAD(TO_CHAR(LEVEL, 'FMXXXXXXXX'), 32, '0')),
                         'agent', 1,
                         CASE WHEN LEVEL <= {{AllChildren}} THEN :parent
                              WHEN MOD(LEVEL, 10) = 0 THEN HEXTORAW('FF' || LPAD(TO_CHAR(MOD(LEVEL, 1000), 'FMXXXX'), 30, '0')) END,
                         MOD(LEVEL, 5), 0, 3, {{T0.UtcTicks}} + LEVEL * 10000000, 1, 1, {{T0.UtcTicks}}
                  FROM dual CONNECT BY LEVEL <= 60000;
                  COMMIT;
                  DBMS_STATS.GATHER_TABLE_STATS('BACKWAVE', 'WORKFLOWS');
                  DBMS_STATS.GATHER_TABLE_STATS('BACKWAVE', 'AGENT_RUN_ATTRIBUTES');
                  DBMS_STATS.GATHER_TABLE_STATS('BACKWAVE', 'AGENT_RUNS');
              END;
              """,
            connection)
        {
            BindByName = true,
            CommandTimeout = 300,
        };
        seed.Parameters.Add(new OracleParameter("parent", OracleDbType.Raw) { Size = 16, Value = parent.ToByteArray() });
        await seed.ExecuteNonQueryAsync();
        return parent;
    }

    private static async Task<List<(string Text, string? Table, long Rows)>> ActualPlanAsync(
        string sql, OracleParameter[] parameters, long limit)
    {
        var tag = $"bw-plan-{Guid.NewGuid():N}";
        await using (var connection = await OracleTestDatabase.OpenAsync())
        {
            await using (var level = new OracleCommand("ALTER SESSION SET STATISTICS_LEVEL = ALL", connection))
            {
                await level.ExecuteNonQueryAsync();
            }
            Assert.StartsWith("SELECT ", sql, StringComparison.Ordinal);
            await using var command = new OracleCommand($"SELECT /* {tag} */ {sql[7..]}", connection) { BindByName = true };
            command.Parameters.AddRange(parameters.Select(parameter => (OracleParameter)parameter.Clone()).ToArray());
            command.Parameters.Add(new OracleParameter("limit", OracleDbType.Int64) { Value = limit });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }
        }
        await using var sys = new OracleConnection(OracleTestDatabase.SysConnectionString);
        await sys.OpenAsync();
        await using var read = new OracleCommand(
            """
            SELECT LPAD(' ', p.depth) || TRIM(p.operation || ' ' || p.options || ' ' || p.object_name)
                       || ' starts=' || p.last_starts || ' rows=' || p.last_output_rows,
                   COALESCE(i.table_name, CASE WHEN p.object_type LIKE 'TABLE%' THEN p.object_name END),
                   NVL(p.last_output_rows, 0)
            FROM v$sql_plan_statistics_all p
            JOIN (SELECT sql_id, child_number FROM v$sql WHERE sql_text LIKE :tagged FETCH FIRST 1 ROWS ONLY) c
              ON c.sql_id = p.sql_id AND c.child_number = p.child_number
            LEFT JOIN dba_indexes i ON i.owner = p.object_owner AND i.index_name = p.object_name
            ORDER BY p.id
            """,
            sys)
        {
            BindByName = true,
        };
        read.Parameters.Add(new OracleParameter("tagged", OracleDbType.Varchar2) { Value = $"SELECT /* {tag} */%" });
        var plan = new List<(string Text, string? Table, long Rows)>();
        await using (var steps = await read.ExecuteReaderAsync())
        {
            while (await steps.ReadAsync())
            {
                plan.Add((steps.GetString(0), steps.IsDBNull(1) ? null : steps.GetString(1), Convert.ToInt64(steps.GetValue(2))));
            }
        }
        Assert.True(plan.Count > 0, $"Oracle kept no plan statistics for the statement tagged {tag}.");
        return plan;
    }

    private static Task<IReadOnlyList<DirtyRunSummary>> ClaimAsync(OracleJobStore store, DateTimeOffset refreshedBefore, DateTimeOffset now)
        => store.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = refreshedBefore, StaleBefore = T0 }, now).AsTask();

    private static async Task<RunSummaryValues> StartAsync(OracleJobStore store, Guid runId, string? text)
    {
        var summary = new RunSummaryValues
        {
            RunId = runId,
            Segment = runId,
            Agent = "triage",
            Version = 1,
            Status = 0,
            StartedAt = T0,
            Principal = text,
            Subject = text,
            FailureReason = text,
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))],
            summary: summary));
        return summary;
    }

    private static async Task StartWithoutASummaryAsync(OracleJobStore store, Guid runId, string name)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition
            {
                WorkflowId = runId, Name = name, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)],
            },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
}
