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

    [Fact]
    public async Task A_job_that_ended_last_before_the_cutoff_goes_in_one_call_behind_more_running_members_than_the_batch()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var running = await RunningWorkflowsAsync(store, "purge-running", 3, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "purge-due", T0.AddHours(1), new JobOutcome.Success());

        Assert.Equal(1, await Capped().PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(2), 32));

        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, running);
    }

    [Fact]
    public async Task A_due_job_between_more_running_members_than_the_batch_goes_within_one_pass_over_the_jobs_past_the_cutoff()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var early = await RunningWorkflowsAsync(store, "purge-early", 2, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "purge-due", T0.AddHours(1), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "purge-late", 2, T0.AddHours(2), new JobOutcome.Success());

        // The newest window holds the 2 late members. The moving window reads the 5 jobs past the cutoff 2 at a time.
        var capped = Capped();
        var purged = 0;
        for (var call = 0; call < 3; call++)
        {
            purged += await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(3), 32);
        }

        Assert.Equal(1, purged);
        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, [.. early, .. late]);
    }

    [Fact]
    public async Task A_dead_workflow_whose_last_member_succeeded_goes_within_one_pass_over_the_dead_jobs_past_the_cutoff()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var dead = new JobOutcome.Failure(null, "boom");
        var early = await RunningWorkflowsAsync(store, "purge-dead-early", 2, T0, dead);
        var workflow = Guid.NewGuid();
        var (failed, succeeded) = (Guid.NewGuid(), Guid.NewGuid());
        await store.EnqueueWorkflowAsync(new WorkflowDefinition
        {
            WorkflowId = workflow,
            Members =
            [
                new NewJob(failed, "prune-test", "{}"u8.ToArray(), "purge-dead-first", T0),
                new NewJob(succeeded, "prune-test", "{}"u8.ToArray(), "purge-dead-last", T0),
            ],
        }, T0);
        await FinishAsync(store, "purge-dead-first", T0.AddHours(1), dead);
        var late = await RunningWorkflowsAsync(store, "purge-dead-late", 2, T0.AddHours(2), dead);
        await FinishAsync(store, "purge-dead-last", T0.AddHours(5), new JobOutcome.Success());

        // The dead jobs past the cutoff are the 4 running members and the workflow's first member, 2 a window.
        var capped = Capped();
        var purged = 0;
        for (var call = 0; call < 3; call++)
        {
            purged += await capped.PurgeTerminalAsync(TerminalStateClass.DeadLetteredOrQuarantined, T0.AddHours(6), 32);
        }

        Assert.Equal(2, purged);
        Assert.Null(await store.GetJobAsync(failed));
        Assert.Null(await store.GetJobAsync(succeeded));
        Assert.DoesNotContain(workflow, (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId));
        await AssertKeptAsync(store, [.. early, .. late]);
    }

    [Fact]
    public async Task A_sweep_with_an_earlier_cutoff_on_the_same_store_does_not_keep_the_moving_window_from_a_due_workflow()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var dead = new JobOutcome.Failure(null, "boom");
        var early = await RunningWorkflowsAsync(store, "purge-cutoffs-early", 2, T0, dead);
        var workflow = Guid.NewGuid();
        var (failed, succeeded) = (Guid.NewGuid(), Guid.NewGuid());
        await store.EnqueueWorkflowAsync(new WorkflowDefinition
        {
            WorkflowId = workflow,
            Members =
            [
                new NewJob(failed, "prune-test", "{}"u8.ToArray(), "purge-cutoffs-first", T0),
                new NewJob(succeeded, "prune-test", "{}"u8.ToArray(), "purge-cutoffs-last", T0),
            ],
        }, T0);
        await FinishAsync(store, "purge-cutoffs-first", T0.AddHours(1), dead);
        var late = await RunningWorkflowsAsync(store, "purge-cutoffs-late", 2, T0.AddHours(2), dead);
        await FinishAsync(store, "purge-cutoffs-last", T0.AddHours(5), new JobOutcome.Success());

        // Another worker group keeps dead jobs longer, so its cutoff is earlier, and both sweep the same store.
        // Its window finds nothing once it passes that cutoff, and that must not start the window over.
        var capped = Capped();
        var purged = 0;
        for (var call = 0; call < 4; call++)
        {
            purged += await capped.PurgeTerminalAsync(TerminalStateClass.DeadLetteredOrQuarantined, T0.AddHours(6), 32);
            purged += await capped.PurgeTerminalAsync(TerminalStateClass.DeadLetteredOrQuarantined, T0.AddMinutes(90), 32);
        }

        Assert.Equal(2, purged);
        Assert.Null(await store.GetJobAsync(failed));
        Assert.Null(await store.GetJobAsync(succeeded));
        Assert.DoesNotContain(workflow, (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId));
        await AssertKeptAsync(store, [.. early, .. late]);
    }

    [Theory]
    [InlineData(3, 10)]
    [InlineData(100, 1)]
    public async Task A_due_job_behind_more_blocked_jobs_than_one_life_walks_goes_across_restarts(int callsPerLife, int lives)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "walk-early", 10, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "walk-due", T0.AddHours(1), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "walk-late", 2, T0.AddHours(2), new JobOutcome.Success());

        for (var life = 0; life < lives; life++)
        {
            var process = Capped();
            for (var call = 0; call < callsPerLife; call++)
            {
                await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(3), 32);
            }
        }

        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, [.. blocked, .. late]);
    }

    [Theory]
    [InlineData(3, 10)]
    [InlineData(100, 1)]
    public async Task The_rest_of_a_dead_workflow_the_batch_split_goes_across_restarts(int callsPerLife, int lives)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "split-early", 10, T0, new JobOutcome.Success());
        var workflow = Guid.NewGuid();
        Guid[] rest = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        await store.EnqueueWorkflowAsync(new WorkflowDefinition
        {
            WorkflowId = workflow,
            Members =
            [
                new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), "split-first", T0),
                .. rest.Select(id => new NewJob(id, "prune-test", "{}"u8.ToArray(), "split-rest", T0)),
            ],
        }, T0);
        await FinishAsync(store, "split-first", T0.AddHours(1), new JobOutcome.Failure(null, "boom"));
        await FinishAsync(store, "split-rest", T0.AddHours(2), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "split-late", 2, T0.AddHours(5), new JobOutcome.Success());

        for (var life = 0; life < lives; life++)
        {
            var process = Capped();
            for (var call = 0; call < callsPerLife; call++)
            {
                await process.PurgeTerminalAsync(TerminalStateClass.DeadLetteredOrQuarantined, T0.AddHours(6), 32);
                await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(6), 32);
            }
        }

        foreach (var member in rest)
        {
            Assert.Null(await store.GetJobAsync(member));
        }
        Assert.DoesNotContain(workflow, (await store.ListWorkflowsAsync()).Select(w => w.WorkflowId));
        await AssertKeptAsync(store, [.. blocked, .. late]);
    }

    [Fact]
    public async Task Two_nodes_move_one_walk()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "nodes-early", 10, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "nodes-due", T0.AddHours(1), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "nodes-late", 2, T0.AddHours(2), new JobOutcome.Success());

        var first = Capped();
        var second = Capped();
        for (var round = 0; round < 3; round++)
        {
            await first.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(3), 32);
            await second.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(3).AddSeconds(1), 32);
        }

        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, [.. blocked, .. late]);
    }

    [Fact]
    public async Task A_wrap_records_its_cutoff_and_only_the_winning_write_of_the_walk_records_it()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "wrap-blocked", 3, T0, new JobOutcome.Success());
        var process = Capped();

        await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), 32);
        var walk = Assert.Single(await process.ListPurgeWalksAsync());
        Assert.Equal(T0.AddHours(1), walk.WrappedCutoff);
        Assert.Equal(T0, walk.Position);
        await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(2), 32);
        walk = Assert.Single(await process.ListPurgeWalksAsync());
        Assert.Equal(T0.AddHours(2), walk.WrappedCutoff);
        Assert.Null(walk.Position);

        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        var read = await process.ReadPurgeWalkAsync(connection, TerminalStateClass.SucceededOrCancelled, default);
        await process.TryMovePurgeWalkAsync(
            connection, TerminalStateClass.SucceededOrCancelled, read, read.Next(T0.AddHours(3), null, batchFilled: false), default);
        await process.TryMovePurgeWalkAsync(
            connection, TerminalStateClass.SucceededOrCancelled, read, read.Next(T0.AddHours(4), null, batchFilled: false), default);
        var won = await process.ReadPurgeWalkAsync(connection, TerminalStateClass.SucceededOrCancelled, default);
        await process.TryMovePurgeWalkAsync(
            connection, TerminalStateClass.SucceededOrCancelled, won with { WrappedCutoff = T0 },
            won.Next(T0.AddHours(5), null, batchFilled: false), default);

        Assert.Equal(T0.AddHours(3), Assert.Single(await process.ListPurgeWalksAsync()).WrappedCutoff);
        await AssertKeptAsync(store, blocked);
    }

    [Fact]
    public async Task A_walk_whose_lead_stopped_sweeping_goes_on_with_the_cutoff_of_the_group_left()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "lead-early", 10, T0, new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "lead-late", 2, T0.AddHours(2), new JobOutcome.Success());
        var beyond = await RunningWorkflowsAsync(store, "lead-beyond", 4, T0.AddHours(10), new JobOutcome.Success());
        var process = Capped();
        for (var call = 0; call < 7; call++)
        {
            await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(20), 32);
        }
        var due = await StandaloneAsync(store, "lead-due", T0.AddHours(1), new JobOutcome.Success());

        for (var call = 0; call < PurgeWalk.StalledCallsBeforeTakeover + 7; call++)
        {
            await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(3), 32);
        }

        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, [.. blocked, .. late, .. beyond]);
    }

    [Theory]
    [InlineData(OracleJobStore.BudgetOwnersWindowSql, "IX_BW_AGENT_BUDGETS_WORKFLOW")]
    [InlineData(OracleJobStore.ReservationOwnersWindowSql, "IX_BW_AGENT_BUDGET_RESERVATIONS_WORKFLOW")]
    public async Task An_owner_window_stops_its_index_scan_at_the_window(string sql, string index)
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        var statementId = $"bw{Guid.NewGuid():N}"[..30];
        var plan = new List<string>();
        await using (var connection = new OracleConnection(OracleTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using (var explain = new OracleCommand(
                $"EXPLAIN PLAN SET STATEMENT_ID = '{statementId}' FOR " +
                sql.Replace(":keyFrom", "HEXTORAW('00000000000000000000000000000000')", StringComparison.Ordinal)
                    .Replace(":keyCount", "501", StringComparison.Ordinal),
                connection))
            {
                await explain.ExecuteNonQueryAsync();
            }
            await using var read = new OracleCommand(
                $"SELECT TRIM(operation || ' ' || options || ' ' || object_name) FROM plan_table WHERE statement_id = '{statementId}' ORDER BY id",
                connection);
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plan.Add(reader.GetString(0));
            }
        }

        var shown = string.Join(" | ", plan);
        Assert.True(plan.Contains("COUNT STOPKEY"), shown);
        Assert.True(plan.Contains($"INDEX RANGE SCAN {index}"), shown);
        Assert.True(!plan.Any(step => step.StartsWith("HASH", StringComparison.Ordinal)
            || (step.StartsWith("SORT", StringComparison.Ordinal) && !step.EndsWith("NOSORT", StringComparison.Ordinal))), shown);
    }

    [Fact]
    public async Task The_closed_reservations_of_a_purged_job_outside_any_workflow_go_in_the_same_call()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var shared = new NewBudget { BudgetKey = "purge-standalone-shared", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100 };
        // Running workflows own closed reservations at lower keys than the job, more of them than the batch.
        var running = await RunningWorkflowsAsync(store, "purge-owners", 3, T0, new JobOutcome.Success());
        foreach (var owner in running)
        {
            var live = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["purge-owners-live"], 1, TimeSpan.FromMinutes(5), T0)));
            await ReserveAndSettleAsync(store, owner, live, shared);
        }
        var job = new NewJob(new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"), "prune-test", "{}"u8.ToArray(), "purge-standalone", T0);
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, TimeSpan.FromMinutes(5), T0)));
        var reservation = await ReserveAndSettleAsync(store, job.JobId, slot, shared);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        Assert.Equal(1, await Capped().PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32));

        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservation, 1));
        Assert.Equal(running.Order(), (await RunIdsAsync("SELECT DISTINCT workflow_id FROM backwave.agent_budget_reservations")).Order());
    }

    [Fact]
    public async Task Budgets_an_older_node_left_clear_within_one_pass_of_the_budget_window()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        await using (var connection = await OracleTestDatabase.OpenAsync())
        {
            foreach (var owner in NewIds(5))
            {
                await using var insert = new OracleCommand(
                    "INSERT INTO backwave.agent_budgets (budget_key, budget_mode, unit, limit_value, consumed, workflow_id) VALUES (:key, 0, 'tokens', 50, 0, :owner)",
                    connection);
                insert.BindByName = true;
                insert.Parameters.Add(new OracleParameter("key", OracleDbType.Varchar2) { Value = $"run:{owner:N}" });
                insert.Parameters.Add(new OracleParameter("owner", OracleDbType.Raw) { Size = 16, Value = owner.ToByteArray() });
                await insert.ExecuteNonQueryAsync();
            }
        }

        // A sweep checks the next 2 of the 5 budget owners in key order, so 3 sweeps pass over every row.
        var capped = Capped();
        for (var sweep = 0; sweep < 3; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
        }

        await using var check = await OracleTestDatabase.OpenAsync();
        await using var count = new OracleCommand("SELECT COUNT(*) FROM backwave.agent_budgets", check);
        Assert.Equal(0, Convert.ToInt32(await count.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task A_purge_batch_of_zero_purges_nothing()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var due = await StandaloneAsync(store, "purge-zero", T0, new JobOutcome.Success());
        var none = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            Bounds = StoreBounds.Default with { MaxPurgeBatch = 0 },
        });

        Assert.Equal(0, await none.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), 32));
        Assert.NotNull(await store.GetJobAsync(due));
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

    // Workflows of two members each: one that ends with the outcome at the instant, and one on <queue>-live that is
    // still Scheduled, so none of their jobs is due.
    private static async Task<Guid[]> RunningWorkflowsAsync(
        IJobStore store, string queue, int count, DateTimeOffset endedAt, JobOutcome outcome)
    {
        var ids = NewIds(count);
        foreach (var workflowId in ids)
        {
            await store.EnqueueWorkflowAsync(new WorkflowDefinition
            {
                WorkflowId = workflowId,
                Members =
                [
                    new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), queue, T0),
                    new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), $"{queue}-live", T0),
                ],
            }, T0);
        }
        await FinishAsync(store, queue, endedAt, outcome);
        return ids;
    }

    private static async Task<Guid> StandaloneAsync(IJobStore store, string queue, DateTimeOffset endedAt, JobOutcome outcome)
    {
        var job = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), queue, T0);
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        await FinishAsync(store, queue, endedAt, outcome);
        return job.JobId;
    }

    private static async Task FinishAsync(IJobStore store, string queue, DateTimeOffset at, JobOutcome outcome)
    {
        foreach (var claimed in await store.ClaimAsync(new ClaimRequest("w1", [queue], 32, TimeSpan.FromMinutes(5), at)))
        {
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, outcome, at));
        }
    }

    private static async Task AssertKeptAsync(IJobStore store, Guid[] workflows)
    {
        foreach (var workflowId in workflows)
        {
            var graph = await store.GetWorkflowAsync(workflowId);
            Assert.NotNull(graph);
            Assert.Equal(2, graph.Members.Count);
        }
    }

    private static async Task<Guid> ReserveAndSettleAsync(IJobStore store, Guid owner, JobRecord slot, NewBudget budget)
    {
        var reservation = new BudgetReservation
        {
            ReservationId = Guid.NewGuid(),
            WorkflowId = owner,
            JobId = slot.JobId,
            Attempt = slot.Attempt,
            Bound = 1,
            Lines = [budget],
        };
        Assert.IsType<BudgetReserveResult.Reserved>(await ((IBudgetStore)store).ReserveAsync(reservation, T0));
        Assert.Equal(BudgetCloseResult.Closed, await ((IBudgetStore)store).SettleAsync(reservation.ReservationId, 1));
        return reservation.ReservationId;
    }
}
