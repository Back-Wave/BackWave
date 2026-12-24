using BackWave.Conformance;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The retention sweep's workflow cleanup takes at most <c>MaxPurgeBatch</c> empty workflow rows per sweep,
/// so a backlog of them clears over several sweeps instead of one unbounded statement. An agent run keeps its
/// taken dedupe keys and its inbox row until the sweep deletes the last workflow of the run. A segment that a node
/// on an older schema version deleted loses its run budgets and reservations at the next sweep.
/// </summary>
[Collection("oracle")]
public sealed class OracleWorkflowPruneTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_backlog_of_empty_workflows_over_the_batch_cap_clears_over_several_sweeps()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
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
        var crashing = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        Assert.Equal(5, (await store.ListWorkflowsAsync()).Count);

        var capped = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var run in new[] { gone, live })
        {
            var segment = await StartSegmentAsync(store, run, workflowId: run);
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Once(run, run), T0));
            Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(WaitFor(segment), T0));
        }

        await OracleTestDatabase.OlderNodePurgeAsync(gone);
        Assert.Equal(new[] { gone, live }.Order(), (await TakenKeyRunsAsync()).Order());

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Equal([live], await TakenKeyRunsAsync());
        Assert.Equal([live], await InboxRunsAsync());
    }

    [Fact]
    public async Task A_run_segment_an_older_node_deleted_loses_its_run_budgets_and_taken_keys_at_the_next_sweep()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        var shared = new NewBudget { BudgetKey = "prune-shared", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100 };
        var reservations = new Dictionary<Guid, (JobRecord Slot, Guid ReservationId)>();
        foreach (var run in new[] { gone, live })
        {
            var budget = new NewBudget { BudgetKey = $"run:{run:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 50, WorkflowId = run };
            var segment = await StartSegmentAsync(store, run, workflowId: run, budget);
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Once(run, run), T0));
            Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(WaitFor(segment), T0));
            var reservation = Reservation(segment, budget, shared);
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
            reservations[run] = (segment.Slot, reservation.ReservationId);
        }
        await SucceedAsync(store, reservations[gone].Slot);

        await OracleTestDatabase.OlderNodePurgeAsync(gone);
        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        var budgets = (await store.GetBudgetsAsync([$"run:{gone:N}", $"run:{live:N}", shared.BudgetKey])).ToDictionary(b => b.BudgetKey);
        Assert.Equal([shared.BudgetKey, $"run:{live:N}"], budgets.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((10L, 10L), (budgets[shared.BudgetKey].Consumed, budgets[shared.BudgetKey].Reserved));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservations[gone].ReservationId, 1));
        Assert.Equal([live], await TakenKeyRunsAsync());
    }

    [Fact]
    public async Task A_run_segment_an_older_node_deleted_with_no_run_budget_loses_its_closed_reservations_at_the_next_sweep()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        var shared = new NewBudget { BudgetKey = "prune-closed-shared", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100 };
        var reservations = new Dictionary<Guid, Guid>();
        foreach (var run in new[] { gone, live })
        {
            var reservation = Reservation(await StartSegmentAsync(store, run, workflowId: run), shared);
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
            Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 3));
            reservations[run] = reservation.ReservationId;
        }

        await OracleTestDatabase.OlderNodePurgeAsync(gone);
        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Equal([live], await RunIdsAsync("SELECT DISTINCT workflow_id FROM backwave.agent_budget_reservations"));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservations[gone], 1));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await store.SettleAsync(reservations[live], 1));
        var budget = Assert.Single(await store.GetBudgetsAsync([shared.BudgetKey]));
        Assert.Equal((6L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task A_purge_deletes_the_workflow_it_empties_while_more_workflows_than_the_batch_cap_stay()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        // The emptied workflow holds the last key, so a window from the first key reaches it last.
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        await SucceedAllAsync(store, "prune-done");

        Assert.Equal(1, await Capped().PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));

        Assert.Equal(live.Order(), (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    [Fact]
    public async Task Empty_workflows_an_earlier_sweep_left_among_live_ones_clear_within_one_pass_over_the_rows()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", NewIds(5));
        await SucceedAllAsync(store, "prune-done");
        var crashing = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        Assert.Equal(11, (await store.ListWorkflowsAsync()).Count);

        // A sweep checks the next 2 of the 11 rows in key order, so 6 sweeps pass over every row.
        var capped = Capped();
        for (var sweep = 0; sweep < 6; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
        }

        Assert.Equal(live.Order(), (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    private static BudgetReservation Reservation((Guid WorkflowId, JobRecord Slot) segment, params NewBudget[] lines) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = segment.WorkflowId,
        JobId = segment.Slot.JobId,
        Attempt = segment.Slot.Attempt,
        Bound = 10,
        Lines = lines,
    };

    private static async Task<(Guid WorkflowId, JobRecord Slot)> StartSegmentAsync(
        OracleJobStore store, Guid run, Guid? workflowId = null, params NewBudget[] budgets)
    {
        var segment = workflowId ?? Guid.NewGuid();
        var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), $"prune-{segment:N}", T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [member] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))], budgets));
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

    private static async Task SucceedAsync(OracleJobStore store, JobRecord slot)
        => Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

    private static Task<List<Guid>> TakenKeyRunsAsync() => RunIdsAsync("SELECT DISTINCT run_id FROM backwave.agent_taken_keys");

    private static Task<List<Guid>> InboxRunsAsync() => RunIdsAsync("SELECT run_id FROM backwave.agent_inboxes");

    private static async Task<List<Guid>> RunIdsAsync(string query)
    {
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var read = new OracleCommand(query, connection);
        var runs = new List<Guid>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            runs.Add(new Guid((byte[])reader.GetValue(0)));
        }
        return runs;
    }

    [Fact]
    public async Task The_window_keeps_moving_while_every_purge_fills_the_batch()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", NewIds(3));
        await SucceedAllAsync(store, "prune-done");
        var crashing = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await crashing.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));

        // Each sweep purges two finished workflows, a full batch, so the window gets its floor of one row a sweep. It
        // walks the 9 rows and any finished one it meets before the sweep deletes it, so 27 sweeps leave it room.
        var capped = Capped();
        for (var sweep = 0; sweep < 27 && (await store.ListWorkflowsAsync()).Count > live.Length; sweep++)
        {
            await EnqueueWorkflowsAsync(store, "prune-full", NewIds(2));
            await SucceedAllAsync(store, "prune-full");
            Assert.Equal(2, await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));
        }

        Assert.Equal(live.Order(), (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId).Order());
    }

    private static OracleJobStore Capped() => new(new OracleStoreOptions
    {
        ConnectionString = OracleTestDatabase.ConnectionString,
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
