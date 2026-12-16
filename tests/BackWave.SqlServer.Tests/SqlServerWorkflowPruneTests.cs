using BackWave.Conformance;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The retention sweep's workflow cleanup takes at most <c>MaxPurgeBatch</c> empty workflow rows per sweep,
/// so a backlog of them clears over several sweeps instead of one unbounded statement. An agent run keeps its
/// taken dedupe keys and its inbox row until the sweep deletes the last workflow of the run.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerWorkflowPruneTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_backlog_of_empty_workflows_over_the_batch_cap_clears_over_several_sweeps()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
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
        var crashing = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        Assert.Equal(5, (await store.ListWorkflowsAsync()).Count);

        var capped = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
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
    public async Task A_run_keeps_its_taken_keys_and_inbox_row_until_the_sweep_deletes_its_last_segment()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = Guid.NewGuid();
        var first = await StartSegmentAsync(store, run);
        var second = await StartSegmentAsync(store, run);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Once(run, first.WorkflowId), T0));
        Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(WaitFor(first), T0));
        await SucceedAsync(store, first.Slot);

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Null(await store.GetWorkflowAsync(first.WorkflowId));
        Assert.Equal([run], await TakenKeyRunsAsync());
        Assert.Equal([run], await InboxRunsAsync());
        Assert.Equal(SignalPostResult.AlreadyPresent, await store.PostSignalAsync(Once(run, second.WorkflowId), T0));

        await SucceedAsync(store, second.Slot);
        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Null(await store.GetWorkflowAsync(second.WorkflowId));
        Assert.Empty(await TakenKeyRunsAsync());
        Assert.Empty(await InboxRunsAsync());
    }

    [Fact]
    public async Task A_run_segment_an_older_node_deleted_loses_its_taken_keys_and_inbox_row_at_the_next_sweep()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var run in new[] { gone, live })
        {
            var segment = await StartSegmentAsync(store, run, workflowId: run);
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Once(run, run), T0));
            Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(WaitFor(segment), T0));
        }

        await SqlServerTestDatabase.OlderNodePurgeAsync(gone);
        Assert.Equal(new[] { gone, live }.Order(), (await TakenKeyRunsAsync()).Order());

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Equal([live], await TakenKeyRunsAsync());
        Assert.Equal([live], await InboxRunsAsync());
    }

    private static async Task<(Guid WorkflowId, JobRecord Slot)> StartSegmentAsync(SqlServerJobStore store, Guid run, Guid? workflowId = null)
    {
        var segment = workflowId ?? Guid.NewGuid();
        var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), $"prune-{segment:N}", T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [member] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))]));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [member.Queue], 1, TimeSpan.FromMinutes(5), T0)));
        return (segment, slot);
    }

    private static SignalPost Once(Guid run, Guid workflowId) => new()
    {
        RunId = run,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = "approve",
        DedupeKey = "once",
        Payload = "yes"u8.ToArray(),
    };

    private static WaitRequest WaitFor((Guid WorkflowId, JobRecord Slot) segment) => new()
    {
        WorkflowId = segment.WorkflowId,
        SlotId = segment.Slot.JobId,
        WaitKey = "approve",
        Successor = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), segment.Slot.Queue, T0.AddDays(1)) { Parents = [segment.Slot.JobId] },
    };

    private static async Task SucceedAsync(SqlServerJobStore store, JobRecord slot)
        => Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

    private static Task<List<Guid>> TakenKeyRunsAsync() => RunIdsAsync("SELECT DISTINCT run_id FROM backwave.agent_taken_keys");

    private static Task<List<Guid>> InboxRunsAsync() => RunIdsAsync("SELECT run_id FROM backwave.agent_inboxes");

    private static async Task<List<Guid>> RunIdsAsync(string query)
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var read = new SqlCommand(query, connection);
        var runs = new List<Guid>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            runs.Add(reader.GetGuid(0));
        }
        return runs;
    }
}
