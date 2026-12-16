using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The parts of the SQL Server state blobs that the Conformance Suite cannot see: a put waits for an open delete
/// of its workflow, and a refused put leaves the caller's transaction usable.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerStateBlobTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job() => new(Guid.NewGuid(), "state-blob", "{}"u8.ToArray(), "default", T0);

    private static byte[] Address(byte seed) => Enumerable.Repeat(seed, StateBlobAddress.Length).ToArray();

    // The foreign key check of the insert waits for the delete of the workflow row and fails once the delete
    // commits, which the retention sweep relies on: a put never leaves a blob under a purged workflow.
    [Fact]
    public async Task APutIntoAWorkflowThatAnOpenDeleteRemoves_WaitsAndFindsNoWorkflow()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job()] }, T0));

        await using var purge = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await purge.OpenAsync();
        await using var purgeTransaction = (SqlTransaction)await purge.BeginTransactionAsync();
        await using (var delete = new SqlCommand(
            "DELETE FROM backwave.jobs WHERE workflow_id = @id; DELETE FROM backwave.workflows WHERE workflow_id = @id",
            purge, purgeTransaction))
        {
            delete.Parameters.AddWithValue("id", workflowId);
            await delete.ExecuteNonQueryAsync();
        }

        var put = store.PutStateBlobAsync(workflowId, Address(1), "state"u8.ToArray()).AsTask();
        await SqlServerLockWaits.UntilBlockedByAsync(purge, put);
        await purgeTransaction.CommitAsync();

        Assert.Equal(StateBlobPutResult.WorkflowNotFound, await put);
        Assert.Null(await store.GetStateBlobAsync(workflowId, Address(1)));
    }

    // A refused insert rolls back only itself, so the caller's transaction goes on and commits its other writes.
    [Fact]
    public async Task RefusedPutsInACallersTransaction_LeaveItsOtherWritesToCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job()] }, T0));
        Assert.Equal(StateBlobPutResult.Stored, await store.PutStateBlobAsync(workflowId, Address(1), "first"u8.ToArray()));
        var callersJob = Job();

        await using (var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(callersJob, T0, transaction));
            Assert.Equal(StateBlobPutResult.AlreadyPresent, await store.PutStateBlobAsync(workflowId, Address(1), "second"u8.ToArray(), transaction));
            Assert.Equal(StateBlobPutResult.WorkflowNotFound, await store.PutStateBlobAsync(Guid.NewGuid(), Address(1), "lost"u8.ToArray(), transaction));
            Assert.Equal(StateBlobPutResult.Stored, await store.PutStateBlobAsync(workflowId, Address(2), "kept"u8.ToArray(), transaction));
            await transaction.CommitAsync();
        }

        Assert.NotNull(await store.GetJobAsync(callersJob.JobId));
        Assert.Equal("first"u8.ToArray(), (await store.GetStateBlobAsync(workflowId, Address(1)))!.Value.ToArray());
        Assert.Equal("kept"u8.ToArray(), (await store.GetStateBlobAsync(workflowId, Address(2)))!.Value.ToArray());
    }
}
