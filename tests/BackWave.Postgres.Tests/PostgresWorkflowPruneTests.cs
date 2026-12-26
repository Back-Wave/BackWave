using BackWave.Conformance;
using BackWave.Storage;
using Npgsql;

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

    [Fact]
    public async Task A_run_segment_an_older_node_deleted_loses_its_run_budgets_and_taken_keys_at_the_next_sweep()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        var shared = new NewBudget { BudgetKey = "prune-shared", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100 };
        var reservations = new Dictionary<Guid, (JobRecord Slot, Guid ReservationId)>();
        foreach (var run in new[] { gone, live })
        {
            var budget = new NewBudget { BudgetKey = $"run:{run:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 50, WorkflowId = run };
            var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), $"prune-{run:N}", T0);
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                new WorkflowDefinition { WorkflowId = run, Members = [member] },
                T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))], [budget]));
            var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [member.Queue], 1, TimeSpan.FromMinutes(5), T0)));
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(
                new SignalPost { RunId = run, WorkflowId = run, SignalId = Guid.NewGuid(), WaitKey = "approve", DedupeKey = "once", Payload = "yes"u8.ToArray() }, T0));
            Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(new WaitRequest
            {
                WorkflowId = run,
                SlotId = slot.JobId,
                WaitKey = "approve",
                Successor = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), member.Queue, T0.AddDays(1)) { Parents = [slot.JobId] },
            }, T0));
            var reservation = new BudgetReservation
            {
                ReservationId = Guid.NewGuid(),
                WorkflowId = run,
                JobId = slot.JobId,
                Attempt = slot.Attempt,
                Bound = 10,
                Lines = [budget, shared],
            };
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
            reservations[run] = (slot, reservation.ReservationId);
        }

        var goneSlot = reservations[gone].Slot;
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(goneSlot.JobId, "w1", goneSlot.Attempt, new JobOutcome.Success(), T0));

        // A node on the previous schema version deletes the segment's jobs and then its empty workflow row, and
        // knows nothing of the Agents tables.
        await using (var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var oldSweep = new NpgsqlCommand(
                "DELETE FROM backwave.jobs WHERE workflow_id = @gone; DELETE FROM backwave.workflows WHERE workflow_id = @gone", connection);
            oldSweep.Parameters.AddWithValue("gone", gone);
            await oldSweep.ExecuteNonQueryAsync();
        }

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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (gone, live) = (Guid.NewGuid(), Guid.NewGuid());
        var shared = new NewBudget { BudgetKey = "prune-closed-shared", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100 };
        var reservations = new Dictionary<Guid, Guid>();
        foreach (var run in new[] { gone, live })
        {
            var member = new NewJob(Guid.NewGuid(), "prune-test", "{}"u8.ToArray(), $"prune-{run:N}", T0);
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                new WorkflowDefinition { WorkflowId = run, Members = [member] },
                T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))]));
            var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [member.Queue], 1, TimeSpan.FromMinutes(5), T0)));
            var reservation = new BudgetReservation
            {
                ReservationId = Guid.NewGuid(),
                WorkflowId = run,
                JobId = slot.JobId,
                Attempt = slot.Attempt,
                Bound = 10,
                Lines = [shared],
            };
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
            Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(reservation.ReservationId, 3));
            reservations[run] = reservation.ReservationId;
        }

        // A node on the previous schema version deletes the segment's jobs and then its empty workflow row, and
        // knows nothing of the Agents tables.
        await using (var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var oldSweep = new NpgsqlCommand(
                "DELETE FROM backwave.jobs WHERE workflow_id = @gone; DELETE FROM backwave.workflows WHERE workflow_id = @gone", connection);
            oldSweep.Parameters.AddWithValue("gone", gone);
            await oldSweep.ExecuteNonQueryAsync();
        }

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);

        Assert.Equal([live], await ReservationSegmentsAsync());
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(reservations[gone], 1));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await store.SettleAsync(reservations[live], 1));
        var budget = Assert.Single(await store.GetBudgetsAsync([shared.BudgetKey]));
        Assert.Equal((6L, 0L), (budget.Consumed, budget.Reserved));
    }

    [Fact]
    public async Task A_purge_deletes_the_workflow_it_empties_while_more_workflows_than_the_batch_cap_stay()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", NewIds(5));
        await SucceedAllAsync(store, "prune-done");
        var crashing = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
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

    private static async Task<List<Guid>> ReservationSegmentsAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand(
            """
            SELECT r.workflow_id FROM backwave.agent_budget_reservations r
            UNION
            SELECT r.workflow_id FROM backwave.agent_budget_reservation_lines l
            JOIN backwave.agent_budget_reservations r ON r.reservation_id = l.reservation_id
            """,
            connection);
        var segments = new List<Guid>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            segments.Add(reader.GetGuid(0));
        }
        return segments;
    }

    private static async Task<List<Guid>> TakenKeyRunsAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand("SELECT DISTINCT run_id FROM backwave.agent_taken_keys", connection);
        var runs = new List<Guid>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            runs.Add(reader.GetGuid(0));
        }
        return runs;
    }

    [Fact]
    public async Task The_window_keeps_moving_while_every_purge_fills_the_batch()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var live = await EnqueueWorkflowsAsync(store, "prune-live", NewIds(6));
        await EnqueueWorkflowsAsync(store, "prune-done", NewIds(3));
        await SucceedAllAsync(store, "prune-done");
        var crashing = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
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
    public async Task Inbox_rows_of_runs_with_no_workflow_clear_within_one_pass_of_the_inbox_window()
    {
        await PostgresTestDatabase.CreateFreshStoreAsync();
        await using (var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand("INSERT INTO backwave.agent_inboxes (run_id) SELECT unnest(@runs)", connection);
            insert.Parameters.AddWithValue("runs", NewIds(5));
            await insert.ExecuteNonQueryAsync();
        }

        // A sweep checks the next 2 of the 5 inbox rows in key order, so 3 sweeps pass over every row.
        var capped = Capped();
        for (var sweep = 0; sweep < 3; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
        }

        await using var check = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await check.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM backwave.agent_inboxes", check);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task A_job_that_ended_last_before_the_cutoff_goes_in_one_call_behind_more_running_members_than_the_batch()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var running = await RunningWorkflowsAsync(store, "purge-running", 3, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "purge-due", T0.AddHours(1), new JobOutcome.Success());

        Assert.Equal(1, await Capped().PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(2), 32));

        Assert.Null(await store.GetJobAsync(due));
        await AssertKeptAsync(store, running);
    }

    [Fact]
    public async Task A_due_job_between_more_running_members_than_the_batch_goes_within_one_pass_over_the_jobs_past_the_cutoff()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "walk-early", 10, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "walk-due", T0.AddHours(1), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "walk-late", 2, T0.AddHours(2), new JobOutcome.Success());

        for (var life = 0; life < lives; life++)
        {
            await using var process = Capped();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
            await using var process = Capped();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "nodes-early", 10, T0, new JobOutcome.Success());
        var due = await StandaloneAsync(store, "nodes-due", T0.AddHours(1), new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "nodes-late", 2, T0.AddHours(2), new JobOutcome.Success());

        await using var first = Capped();
        await using var second = Capped();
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "wrap-blocked", 3, T0, new JobOutcome.Success());
        await using var process = Capped();

        await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), 32);
        var walk = Assert.Single(await process.ListPurgeWalksAsync());
        Assert.Equal(T0.AddHours(1), walk.WrappedCutoff);
        Assert.Equal(T0, walk.Position);
        await process.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(2), 32);
        walk = Assert.Single(await process.ListPurgeWalksAsync());
        Assert.Equal(T0.AddHours(2), walk.WrappedCutoff);
        Assert.Null(walk.Position);

        await using var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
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
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var blocked = await RunningWorkflowsAsync(store, "lead-early", 10, T0, new JobOutcome.Success());
        var late = await RunningWorkflowsAsync(store, "lead-late", 2, T0.AddHours(2), new JobOutcome.Success());
        var beyond = await RunningWorkflowsAsync(store, "lead-beyond", 4, T0.AddHours(10), new JobOutcome.Success());
        await using var process = Capped();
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

    [Fact]
    public async Task The_closed_reservations_of_a_purged_job_outside_any_workflow_go_in_the_same_call()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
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
        Assert.Equal(running.Order(), (await ReservationSegmentsAsync()).Order());
    }

    [Fact]
    public async Task Budgets_an_older_node_left_clear_within_one_pass_of_the_budget_window()
    {
        await PostgresTestDatabase.CreateFreshStoreAsync();
        await using (var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                SELECT 'run:' || o, 0, 'tokens', 50, 0, o FROM unnest(@owners) AS o
                """,
                connection);
            insert.Parameters.AddWithValue("owners", NewIds(5));
            await insert.ExecuteNonQueryAsync();
        }

        // A sweep checks the next 2 of the 5 budget owners in key order, so 3 sweeps pass over every row.
        var capped = Capped();
        for (var sweep = 0; sweep < 3; sweep++)
        {
            await capped.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 32);
        }

        await using var check = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await check.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM backwave.agent_budgets", check);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task A_purge_batch_of_zero_purges_nothing()
    {
        var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var due = await StandaloneAsync(store, "purge-zero", T0, new JobOutcome.Success());
        var none = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
            Bounds = StoreBounds.Default with { MaxPurgeBatch = 0 },
        });

        Assert.Equal(0, await none.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), 32));
        Assert.NotNull(await store.GetJobAsync(due));
    }

    private static PostgresJobStore Capped() => new(new PostgresStoreOptions
    {
        ConnectionString = PostgresTestDatabase.ConnectionString,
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
