using BackWave.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteRunSummaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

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
