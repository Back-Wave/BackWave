using System.Data;
using System.Data.SqlTypes;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The part of the SQL Server run summary store that the Conformance Suite cannot see: SQL Server ignores trailing
/// spaces in every string comparison, also under a BIN2 collation, so the agents of the dirty list and the attribute
/// filter of the list must still tell 'a' from 'a '. Its locks: a claim skips a row that another transaction holds
/// instead of waiting for it, a reconcile reads a run's index rows as they are once it holds the run's row, and a run
/// start in a SERIALIZABLE transaction locks no other run's row.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerRunSummaryTests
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
