using BackWave.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteRunSummaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A node of the release before this schema writes a summary with no budget hold columns in its statement. It keeps
    // working on this schema, and it leaves the hold a later node wrote as it was.
    [Fact]
    public async Task AWriteOfTheReleaseBeforeTheBudgetHoldColumns_StillWrites_AndLeavesTheHoldItDoesNotName()
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        var run = Guid.NewGuid();
        await using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(temp.Store, run, transaction));
            transaction.Commit();
        }
        await temp.Store.MarkRunsDirtyAsync([run]);
        var held = new RunSummaryValues
        {
            RunId = run, Segment = run, Agent = "triage", Version = 1, Status = 2, WaitReason = 5, WaitingSince = T0.AddSeconds(5), Attention = true,
            NodeExecutions = 1, StartedAt = T0,
            BudgetHold = new RunSummaryBudgetHold
            {
                Effect = "payments.refund", ScopeKey = "$run", ScopeValue = run.ToString("D"), Unit = "cents", Bound = 4_000, Since = T0.AddSeconds(5),
            },
        };
        var dirty = Assert.Single(await temp.Store.ClaimDirtyRunSummariesAsync(
            new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue }, T0.AddSeconds(6)));
        Assert.Equal([true], await temp.Store.WriteRunSummariesAsync([new RunSummaryWrite(held, dirty.Version, null, null)], T0.AddSeconds(6)));

        // The SET list of the release before, which names no budget hold column.
        await using (var update = connection.CreateCommand())
        {
            update.CommandText =
                """
                UPDATE backwave_agent_runs SET
                    segment_id = segment_id, agent = 'triage', version = 1, principal = NULL, subject = NULL,
                    parent_run_id = NULL, status = 2, wait_reason = 1, waiting_since = $waitingSince,
                    attention = 1, failure_reason = NULL, node_executions = 2,
                    started_at = started_at, ended_at = NULL, clean_version = dirty_version, refreshed_at = $now,
                    stale_from = NULL, walk_from = NULL
                """;
            update.Parameters.AddWithValue("$waitingSince", T0.AddSeconds(9).UtcTicks);
            update.Parameters.AddWithValue("$now", T0.AddSeconds(10).UtcTicks);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var row = Assert.Single(await temp.Store.ListRunSummariesAsync(new RunSummaryQuery()));
        Assert.Equal(held with { WaitReason = 1, WaitingSince = T0.AddSeconds(9), NodeExecutions = 2 }, row.Summary);
    }

    [Fact]
    public async Task ARunStartInTheCallersTransaction_ThatRollsBackOrFaults_LeavesNoRow_AndTheCallersOtherWritesCommit()
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        var otherJob = new NewJob(Guid.NewGuid(), "other", "{}"u8.ToArray(), "default", T0);

        var rolledBack = Guid.NewGuid();
        await using (var transaction = connection.BeginTransaction())
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(temp.Store, rolledBack, transaction));
            transaction.Rollback();
        }
        Assert.Equal(0L, await CountRowsAsync(connection));

        await using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER planted_fault BEFORE INSERT ON backwave_agent_runs BEGIN SELECT RAISE(ABORT, 'planted'); END";
            await trigger.ExecuteNonQueryAsync();
        }
        var faulted = Guid.NewGuid();
        await using (var transaction = connection.BeginTransaction())
        {
            var fault = await Assert.ThrowsAsync<SqliteException>(async () => await StartAsync(temp.Store, faulted, transaction));
            Assert.Contains("planted", fault.Message, StringComparison.Ordinal);
            Assert.Equal(EnqueueResult.Ok, await temp.Store.EnqueueAsync(otherJob, T0, transaction));
            transaction.Commit();
        }

        Assert.Null(await temp.Store.GetWorkflowAsync(faulted));
        Assert.Empty(await temp.Store.GetRunAttributesAsync(faulted));
        Assert.NotNull(await temp.Store.GetJobAsync(otherJob.JobId));
        Assert.Equal(0L, await CountRowsAsync(connection));
    }

    [Fact]
    public async Task ARunStartInTheCallersTransaction_WhoseRollbackFailsToo_ThrowsTheFaultThatEndedTheStart_AndRollsBackTheTransaction()
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        await using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "CREATE TRIGGER planted_fault BEFORE INSERT ON backwave_agent_runs BEGIN SELECT RAISE(ABORT, 'planted'); END";
            await trigger.ExecuteNonQueryAsync();
        }
        strdelegate_authorizer refuseRollbackTo = (_, action, operation, _, _, _)
            => action == raw.SQLITE_SAVEPOINT && operation == "ROLLBACK" ? raw.SQLITE_DENY : raw.SQLITE_OK;
        raw.sqlite3_set_authorizer(connection.Handle, refuseRollbackTo, null);
        await using var transaction = connection.BeginTransaction();

        var runId = Guid.NewGuid();
        var fault = await Assert.ThrowsAsync<SqliteException>(async () => await StartAsync(temp.Store, runId, transaction));

        Assert.Contains("planted", fault.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(transaction.Commit);
        Assert.Null(await temp.Store.GetWorkflowAsync(runId));
        Assert.Empty(await temp.Store.GetRunAttributesAsync(runId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AParentAndTenantCount_FindsTheChildrenByTheParentIndex_NotByAScan(bool analyzed)
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        var parent = Guid.NewGuid();
        await SeedTenantWithChildrenAsync(connection, parent, analyzed);
        RunSummaryFilter children = new() { ParentRunId = parent, Attributes = [new("tenant", "beta")] };
        (string Shape, (string Sql, SqliteParameter[] Parameters) Statement)[] shapes =
        [
            ("count", SqliteJobStore.CountStatement(children, 10_001)),
            ("grouped count", SqliteJobStore.GroupCountStatement(children, 100_001)),
        ];

        Assert.Equal(12, await temp.Store.CountRunSummariesAsync(children, 10_001));
        Assert.Equal(12, (await temp.Store.CountRunSummaryGroupsAsync(children, 100_001)).Sum(group => group.Count));
        foreach (var (shape, (sql, parameters)) in shapes)
        {
            await using var explain = connection.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
            explain.Parameters.AddRange(parameters.Select(parameter => new SqliteParameter(parameter.ParameterName, parameter.Value)));
            var steps = new List<string>();
            await using (var reader = await explain.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    steps.Add(reader.GetString(3));
                }
            }
            var plan = string.Join(" | ", steps);
            Assert.True(steps.Any(step => step.StartsWith("SEARCH s USING", StringComparison.Ordinal)
                && step.Contains("INDEX ix_backwave_agent_runs_parent (parent_run_id=?)", StringComparison.Ordinal)), $"{shape}: {plan}");
            Assert.True(steps.Any(step => step.StartsWith("SEARCH a ", StringComparison.Ordinal)
                && step.Contains("(key=? AND value=? AND workflow_id=?)", StringComparison.Ordinal)), $"{shape}: {plan}");
            Assert.True(!steps.Any(step => step.StartsWith("SCAN s", StringComparison.Ordinal) || step.StartsWith("SCAN a", StringComparison.Ordinal)), $"{shape}: {plan}");
        }
    }

    private static async Task SeedTenantWithChildrenAsync(SqliteConnection connection, Guid parent, bool analyzed)
    {
        await using var seed = connection.CreateCommand();
        seed.CommandText =
            $"""
             CREATE TEMP TABLE runs AS
             WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 60000)
             SELECT i, printf('%08x-0000-4000-8000-000000000000', i) AS id FROM n;
             INSERT INTO backwave_workflows (workflow_id, name, created_at) SELECT id, 'agent', 0 FROM runs;
             INSERT INTO backwave_agent_run_attributes (key, value, workflow_id)
             SELECT '$run', id, id FROM runs
             UNION ALL
             SELECT 'tenant', CASE WHEN i % 6 = 0 THEN 'acme' ELSE 'beta' END, id FROM runs;
             INSERT INTO backwave_agent_runs (
                 run_id, segment_id, agent, version, parent_run_id, status, attention, node_executions, started_at,
                 dirty_version, clean_version, refreshed_at)
             SELECT id, id, 'agent', 1,
                    CASE WHEN i <= 14 THEN $parent WHEN i % 10 = 0 THEN printf('ffffffff-0000-4000-8000-%012x', i % 1000) END,
                    i % 5, 0, 3, {T0.UtcTicks} + i * 10000000, 1, 1, {T0.UtcTicks}
             FROM runs;
             DROP TABLE runs;
             {(analyzed ? "ANALYZE;" : "")}
             """;
        seed.Parameters.AddWithValue("$parent", parent.ToString("D"));
        await seed.ExecuteNonQueryAsync();
    }

    private static Task<WorkflowEnqueueResult> StartAsync(SqliteJobStore store, Guid runId, SqliteTransaction transaction)
        => store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new(RunAttribute.RunKey, runId.ToString("D"))],
            summary: new RunSummaryValues { RunId = runId, Segment = runId, Agent = "triage", Version = 1, Status = 0, StartedAt = T0 },
            transaction: transaction).AsTask();

    private static async Task<long> CountRowsAsync(SqliteConnection connection)
    {
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM backwave_agent_runs";
        return (long)(await count.ExecuteScalarAsync())!;
    }
}
