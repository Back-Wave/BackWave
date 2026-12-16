using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteRunStartTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ARunStartThatThrowsInTheCallersTransaction_LeavesNothingForTheCallerToCommit()
    {
        const string WrittenAfterTheWorkflowAndItsState = "backwave_agent_run_attributes";
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        await using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText =
                $"CREATE TRIGGER planted_fault BEFORE INSERT ON {WrittenAfterTheWorkflowAndItsState} BEGIN SELECT RAISE(ABORT, 'planted'); END";
            await trigger.ExecuteNonQueryAsync();
        }
        var (runId, address) = (Guid.NewGuid(), new byte[StateBlobAddress.Length]);
        var otherJob = new NewJob(Guid.NewGuid(), "other", "{}"u8.ToArray(), "default", T0);

        await using (var transaction = connection.BeginTransaction())
        {
            var start = new WorkflowDefinition
            {
                WorkflowId = runId,
                Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)],
            };
            await Assert.ThrowsAsync<SqliteException>(async () => await temp.Store.StartRunAsync(
                start, T0, address, "state"u8.ToArray(), [new("tenant", "acme")], transaction: transaction));
            Assert.Equal(EnqueueResult.Ok, await temp.Store.EnqueueAsync(otherJob, T0, transaction));
            transaction.Commit();
        }

        Assert.Null(await temp.Store.GetWorkflowAsync(runId));
        Assert.Null(await temp.Store.GetStateBlobAsync(runId, address));
        Assert.NotNull(await temp.Store.GetJobAsync(otherJob.JobId));
    }
}
