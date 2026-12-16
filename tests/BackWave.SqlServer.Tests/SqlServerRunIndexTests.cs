using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The parts of the SQL Server run index that the Conformance Suite cannot see: the run_id a $run row carries, the
/// savepoint that takes a caller's transaction back when a run start is rejected after its first insert, and the
/// refusal of a run's budgets by a store that keeps none.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerRunIndexTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job(Guid? jobId = null) => new(jobId ?? Guid.NewGuid(), "run-index", "{}"u8.ToArray(), "default", T0);

    [Fact]
    public async Task ARunRow_CarriesTheRunIdItNames_AndNoOtherRowDoes()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (segment, run, upper) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute(RunAttribute.RunKey, run.ToString("D")), new RunAttribute("tenant", run.ToString("D"))]));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = upper, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute(RunAttribute.RunKey, upper.ToString("D").ToUpperInvariant())]));

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT workflow_id, [key], run_id FROM backwave.agent_run_attributes", connection);
        var rows = new List<(Guid Workflow, string Key, Guid? RunId)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        }

        Assert.Equal(
            [(segment, RunAttribute.RunKey, run), (segment, "tenant", null), (upper, RunAttribute.RunKey, null)],
            rows.OrderBy(r => r.Workflow == segment ? 0 : 1).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Workflow, r.Key, r.RunId)));
    }

    // A member another transaction inserts first passes the start's unlocked existence check, so the start writes
    // the workflow row before the member insert waits on the primary key and fails it. The caller's transaction then
    // goes on with its own earlier write and nothing of the start.
    [Fact]
    public async Task AStartRejectedAfterItsFirstInsert_LeavesNothingInTheCallersTransaction()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (member, earlier, runId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var address = new byte[StateBlobAddress.Length];

        await using var other = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await other.OpenAsync();
        await using var otherTransaction = (SqlTransaction)await other.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(member), T0, otherTransaction));

        await using var caller = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await caller.OpenAsync();
        await using var callerTransaction = (SqlTransaction)await caller.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(earlier), T0, callerTransaction));
        var start = store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job(member)] }, T0, address, "s"u8.ToArray(),
            [new RunAttribute("tenant", "rejected")], transaction: callerTransaction).AsTask();
        await SqlServerLockWaits.UntilBlockedByAsync(other, start);
        await otherTransaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.DuplicateMember, await start);
        await callerTransaction.CommitAsync();
        Assert.NotNull(await store.GetJobAsync(earlier));
        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Null(await store.GetStateBlobAsync(runId, address));
        Assert.Empty(await store.FindRunsAsync("tenant", "rejected", null, 10));
    }

    // The index compares ordinal: tenant=acme and tenant='acme ' are two attributes, which one run can hold both of,
    // though SQL Server pads trailing spaces in every string comparison.
    [Fact]
    public async Task AttributesThatDifferOnlyByATrailingSpace_AreTwoAttributes()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (both, spaced) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = both, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute("tenant", "acme"), new RunAttribute("tenant", "acme "), new RunAttribute("tenant ", "acme")]));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = spaced, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute("tenant", "acme ")]));

        Assert.Equal([both], await store.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal(new[] { both, spaced }.Order(), (await store.FindRunsAsync("tenant", "acme ", null, 10)).Order());
        Assert.Equal([both], await store.FindRunsAsync("tenant ", "acme", null, 10));
        Assert.Equal(
            [new RunAttribute("tenant", "acme"), new RunAttribute("tenant", "acme "), new RunAttribute("tenant ", "acme")],
            await store.GetRunAttributesAsync(both));
    }

    // The store keeps no budgets yet, so a run start that names one is refused before it writes anything.
    [Fact]
    public async Task ARunStartWithBudgets_IsRefused_AndWritesNothing()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var budget = new NewBudget { BudgetKey = $"run:{runId:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10, WorkflowId = runId };

        await Assert.ThrowsAsync<NotSupportedException>(async () => await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job()] }, T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(),
            [new RunAttribute("tenant", "budgeted")], [budget]));

        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Empty(await store.FindRunsAsync("tenant", "budgeted", null, 10));
    }
}
