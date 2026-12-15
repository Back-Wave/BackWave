using BackWave.Conformance;
using BackWave.Storage;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The retention sweep's workflow cleanup takes at most <c>MaxPurgeBatch</c> empty workflow rows per sweep,
/// so a backlog of them clears over several sweeps instead of one unbounded statement.
/// </summary>
[Collection("postgres")]
public sealed class PostgresWorkflowPruneTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_backlog_of_empty_workflows_over_the_batch_cap_clears_over_several_sweeps()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        for (var i = 0; i < 5; i++)
        {
            var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), "prune", T0);
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [member] }, T0);
        }
        foreach (var claimed in await store.ClaimAsync(new ClaimRequest("w1", ["prune"], 32, TimeSpan.FromMinutes(5), T0)))
        {
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        }

        // A sweep that deletes every member job and then fails before its cleanup commits leaves five
        // empty workflow rows, as a crash between the two would.
        var crashing = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        Assert.Equal(5, (await store.ListWorkflowsAsync()).Count);

        var capped = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
            Bounds = StoreBounds.Default with { MaxPurgeBatch = 2 },
        });
        var remaining = new List<int>();
        for (var sweep = 0; sweep < 3; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
            remaining.Add((await store.ListWorkflowsAsync()).Count);
        }
        Assert.Equal([3, 1, 0], remaining);
    }

    [Fact]
    public async Task A_purge_pass_that_deletes_some_members_keeps_the_edges_of_the_deleted_ones()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        var root = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), "prune-edges", T0);
        var leaf = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), "prune-edges", T0) { Parents = [root.JobId] };
        await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [root, leaf] }, T0);
        foreach (var _ in new[] { root, leaf })
        {
            var claimed = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["prune-edges"], 1, TimeSpan.FromMinutes(5), T0)));
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        }

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, maxJobs: 1));

        var graph = await store.GetWorkflowAsync(workflowId);
        Assert.Equal([leaf.JobId], graph!.Members.Select(m => m.JobId));
        Assert.Equal([new WorkflowEdge(root.JobId, leaf.JobId)], graph.Edges);
    }
}
