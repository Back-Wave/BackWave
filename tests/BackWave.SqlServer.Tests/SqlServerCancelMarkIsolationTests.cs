using System.Data;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// An op that a cancel mark refuses sees every mark that committed before it read the mark, whatever the isolation
/// level of the transaction it runs in. An append, a hold's successor, and a continuation read the mark with a locking
/// read, which reads the latest committed row also in a SNAPSHOT transaction whose snapshot is older than the mark.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerCancelMarkIsolationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("append to the workflow", IsolationLevel.Snapshot)]
    [InlineData("append to the workflow", IsolationLevel.Serializable)]
    [InlineData("hold a slot of the workflow", IsolationLevel.Snapshot)]
    [InlineData("hold a slot of the workflow", IsolationLevel.Serializable)]
    [InlineData("continue the run", IsolationLevel.Snapshot)]
    [InlineData("continue the run", IsolationLevel.Serializable)]
    public async Task AnOpInACallersTransaction_SeesACancelMarkThatCommittedAfterTheTransactionsFirstRead_AndIsRefused(
        string op, IsolationLevel level)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await SqlServerBudgetTests.AllowSnapshotIsolationAsync();
        var (workflowId, act, nothingWritten) = await ArrangeAsync(store, op);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(level);
        await FirstReadAsync(transaction);
        Assert.True(await store.MarkWorkflowCancelledAsync(workflowId, T0));
        if (level == IsolationLevel.Snapshot)
        {
            Assert.False(await IsMarkedAsync(transaction, workflowId), "The snapshot began after the mark, so the test shows nothing.");
        }

        await act(transaction);
        await transaction.CommitAsync();

        await nothingWritten();
    }

    private static async Task<(Guid WorkflowId, Func<SqlTransaction, Task> Act, Func<Task> NothingWritten)> ArrangeAsync(
        SqlServerJobStore store, string op)
    {
        var workflowId = Guid.NewGuid();
        var queue = $"marked-{workflowId:N}";
        switch (op)
        {
            case "append to the workflow":
            {
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
                    new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
                var appended = Job(queue);
                return (workflowId,
                    async transaction => Assert.Equal(WorkflowEnqueueResult.WorkflowCancelled, await store.EnqueueWorkflowAsync(
                        new WorkflowDefinition { WorkflowId = workflowId, Members = [appended], IsAppend = true }, T0, transaction)),
                    async () => Assert.Null(await store.GetJobAsync(appended.JobId)));
            }
            case "hold a slot of the workflow":
            {
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
                    new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
                var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
                var hold = new ControlHoldRequest
                {
                    WorkflowId = workflowId,
                    SlotId = slot.JobId,
                    Attempt = slot.Attempt,
                    Successor = Job(queue) with { Parents = [slot.JobId] },
                    Reason = HoldReason.Paused,
                    ControlId = Guid.NewGuid(),
                };
                return (workflowId,
                    async transaction => Assert.IsType<WaitDecision.RunEnded>(await store.HoldAsync(hold, T0, transaction)),
                    async () =>
                    {
                        Assert.Empty(await store.ListHoldsAsync(workflowId));
                        Assert.Null(await store.GetJobAsync(hold.Successor.JobId));
                    });
            }
            case "continue the run":
            {
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                    new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] },
                    T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, workflowId.ToString("D"))]));
                Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
                var continuation = new RunContinuation
                {
                    RunId = workflowId,
                    From = workflowId,
                    Segment = new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [Job(queue)] },
                    Attributes = [],
                    States = [Address(1)],
                    OutputAddress = Address(2),
                    Output = "output"u8.ToArray(),
                };
                return (workflowId,
                    async transaction => Assert.Equal(WorkflowEnqueueResult.WorkflowCancelled, await store.ContinueRunAsync(continuation, T0, transaction)),
                    async () => Assert.Null(await store.GetWorkflowAsync(continuation.Segment.WorkflowId)));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(op), op, null);
        }
    }

    // A SNAPSHOT transaction's snapshot begins at its first read. This one reads a key of no row, so under SERIALIZABLE
    // it locks no row that the mark or the op writes.
    private static async Task FirstReadAsync(SqlTransaction transaction)
    {
        await using var read = new SqlCommand("SELECT COUNT(*) FROM backwave.jobs WHERE job_id = @id", transaction.Connection, transaction);
        read.Parameters.AddWithValue("id", Guid.NewGuid());
        Assert.Equal(0, (int)(await read.ExecuteScalarAsync())!);
    }

    private static async Task<bool> IsMarkedAsync(SqlTransaction transaction, Guid workflowId)
    {
        await using var read = new SqlCommand(
            "SELECT COUNT(*) FROM backwave.workflows WHERE workflow_id = @id AND cancelled_at IS NOT NULL", transaction.Connection, transaction);
        read.Parameters.AddWithValue("id", workflowId);
        return (int)(await read.ExecuteScalarAsync())! == 1;
    }

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "mark-probe", "{}"u8.ToArray(), queue, T0);

    private static byte[] Address(byte seed) => Enumerable.Repeat(seed, StateBlobAddress.Length).ToArray();
}
