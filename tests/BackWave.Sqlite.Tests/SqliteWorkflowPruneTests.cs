using BackWave.Conformance;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

/// <summary>
/// The retention sweep's workflow cleanup checks the workflows its purge just emptied, and then a window of the next
/// workflows rows in key order, at most <c>MaxPurgeBatch</c> in all. So an emptied workflow goes in the same call,
/// and a row an earlier sweep left empty goes within one pass of the window over the table.
/// </summary>
public sealed class SqliteWorkflowPruneTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_purge_deletes_the_workflow_it_empties_while_more_workflows_than_the_batch_cap_stay()
    {
        await using var temp = TempSqliteStore.Create();
        // The emptied workflow holds the last key, so a window from the first key reaches it last.
        var live = await EnqueueWorkflowsAsync(temp.Store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(temp.Store, "prune-done", new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        await SucceedAllAsync(temp.Store, "prune-done");

        await using var capped = Capped(temp);
        Assert.Equal(1, await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));

        Assert.Equal(live.Order(), (await temp.Store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    [Fact]
    public async Task Empty_workflows_an_earlier_sweep_left_among_live_ones_clear_within_one_pass_over_the_rows()
    {
        await using var temp = TempSqliteStore.Create();
        var live = await EnqueueWorkflowsAsync(temp.Store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(temp.Store, "prune-done", NewIds(5));
        await SucceedAllAsync(temp.Store, "prune-done");
        await using var crashing = new SqliteJobStore(new SqliteStoreOptions
        {
            ConnectionString = $"Data Source={temp.Path}",
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        Assert.Equal(11, (await temp.Store.ListWorkflowsAsync()).Count);

        // A sweep checks the next 2 of the 11 rows in key order, so 6 sweeps pass over every row.
        await using var capped = Capped(temp);
        for (var sweep = 0; sweep < 6; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
        }

        Assert.Equal(live.Order(), (await temp.Store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    [Fact]
    public async Task The_window_keeps_moving_while_every_purge_fills_the_batch()
    {
        await using var temp = TempSqliteStore.Create();
        var store = temp.Store;
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", NewIds(3));
        await SucceedAllAsync(store, "prune-done");
        await using var crashing = new SqliteJobStore(new SqliteStoreOptions
        {
            ConnectionString = $"Data Source={temp.Path}",
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));

        // Each sweep purges two finished workflows, a full batch, so the window gets its floor of one row a sweep. It
        // walks the 9 rows and any finished one it meets before the sweep deletes it, so 27 sweeps leave it room.
        await using var capped = Capped(temp);
        for (var sweep = 0; sweep < 27 && (await store.ListWorkflowsAsync()).Count > live.Length; sweep++)
        {
            await EnqueueWorkflowsAsync(store, "prune-full", NewIds(2));
            await SucceedAllAsync(store, "prune-full");
            Assert.Equal(2, await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        }

        Assert.Equal(live.Order(), (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    private static SqliteJobStore Capped(TempSqliteStore temp) => new(new SqliteStoreOptions
    {
        ConnectionString = $"Data Source={temp.Path}",
        Bounds = StoreBounds.Default with { MaxPurgeBatch = 2 },
    });

    private static Guid[] NewIds(int count) => [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())];

    private static async Task<Guid[]> EnqueueWorkflowsAsync(IJobStore store, string queue, params Guid[] workflowIds)
    {
        foreach (var workflowId in workflowIds)
        {
            var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), queue, T0);
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [member] }, T0);
        }
        return workflowIds;
    }

    private static async Task SucceedAllAsync(IJobStore store, string queue)
    {
        foreach (var claimed in await store.ClaimAsync(new ClaimRequest("w1", [queue], 32, TimeSpan.FromMinutes(5), T0)))
        {
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        }
    }
}
