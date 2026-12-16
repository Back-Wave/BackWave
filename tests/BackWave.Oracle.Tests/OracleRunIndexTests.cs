using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The parts of the Oracle run index that the Conformance Suite cannot see: the run_id column a $run row
/// carries, and the savepoint that takes a caller's transaction back when a run start is rejected after its
/// first insert.
/// </summary>
[Collection("oracle")]
public sealed class OracleRunIndexTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job(Guid? jobId = null) => new(jobId ?? Guid.NewGuid(), "run-index", "{}"u8.ToArray(), "default", T0);

    [Fact]
    public async Task ARunRow_CarriesTheRunIdItNames_AndNoOtherRowDoes()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (segment, run, upper) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute(RunAttribute.RunKey, run.ToString("D")), new RunAttribute("tenant", run.ToString("D"))]));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = upper, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute(RunAttribute.RunKey, upper.ToString("D").ToUpperInvariant())]));

        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT workflow_id, key, run_id FROM backwave.agent_run_attributes";
        var rows = new List<(Guid Workflow, string Key, Guid? RunId)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((new Guid((byte[])reader[0]), reader.GetString(1), reader.IsDBNull(2) ? null : new Guid((byte[])reader[2])));
        }

        Assert.Equal(
            [(segment, RunAttribute.RunKey, run), (segment, "tenant", null), (upper, RunAttribute.RunKey, null)],
            rows.OrderBy(r => r.Workflow == segment ? 0 : 1).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Workflow, r.Key, r.RunId)));
    }

    // A member another transaction inserts first passes the start's unlocked existence check, so the start
    // writes the workflow row before the member insert waits on the primary key and fails it. The caller's
    // transaction then goes on with its own earlier write and nothing of the start.
    [Fact]
    public async Task AStartRejectedAfterItsFirstInsert_LeavesNothingInTheCallersTransaction()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (member, earlier, runId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var address = new byte[StateBlobAddress.Length];

        await using var other = new OracleConnection(OracleTestDatabase.ConnectionString);
        await other.OpenAsync();
        await using var otherTransaction = (OracleTransaction)await other.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(member), T0, otherTransaction));

        await using var caller = new OracleConnection(OracleTestDatabase.ConnectionString);
        await caller.OpenAsync();
        await using var callerTransaction = (OracleTransaction)await caller.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(earlier), T0, callerTransaction));
        var start = store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job(member)] }, T0, address, "s"u8.ToArray(),
            [new RunAttribute("tenant", "rejected")], transaction: callerTransaction).AsTask();
        await WaitUntilASessionWaitsOnARowLockAsync();
        await otherTransaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.DuplicateMember, await start);
        await callerTransaction.CommitAsync();
        Assert.NotNull(await store.GetJobAsync(earlier));
        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Null(await store.GetStateBlobAsync(runId, address));
        Assert.Empty(await store.FindRunsAsync("tenant", "rejected", null, 10));
    }

    // Polls until a session of the test user waits on another transaction's row lock. Fails the test after 30
    // seconds.
    private static async Task WaitUntilASessionWaitsOnARowLockAsync()
    {
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var waiting = connection.CreateCommand();
        waiting.CommandText =
            "SELECT count(*) FROM v$session WHERE username = USER AND state = 'WAITING' AND event LIKE 'enq: TX%'";
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (Convert.ToInt32(await waiting.ExecuteScalarAsync()) == 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("No session waited on a row lock within 30 seconds.");
            }
            await Task.Delay(50);
        }
    }
}
