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
}
