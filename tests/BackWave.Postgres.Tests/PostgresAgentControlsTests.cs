using BackWave.Pro.Agents;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

[Collection("postgres")]
public sealed class PostgresAgentControlsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConcurrentAppliesOfOneId_ApplyItOnce_AndTheRestAreAlreadyPresent()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var control = Control();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            await store.ApplyControlAsync(control, null, T0))));

        Assert.Equal(1, results.Count(r => r == ControlApplyResult.Applied));
        Assert.Equal(15, results.Count(r => r == ControlApplyResult.AlreadyPresent));
        Assert.Equal(1, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task ARejectedJobInACallersTransaction_Throws_AndTakesBackOnlyItsControlWrite()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var existing = Job("default");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(existing, T0));
        var (rejected, kept) = (Control(), Control());
        await using var connection = await OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ApplyControlAsync(rejected, existing, T0, transaction));
            Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(kept, null, T0, transaction));
            await transaction.CommitAsync();
        }

        Assert.Null(await store.GetControlAsync(rejected.ControlId));
        Assert.Equal(1, (await store.GetControlAsync(kept.ControlId))!.Epoch);
        Assert.Equal(1, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task TheJobOfAnApplyAndALift_SendsItsQueueAHint_WithTheCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var queue = $"controls-{Guid.NewGuid():N}";
        var control = Control();
        await using var listener = await HintListener.StartAsync();

        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, Job(queue), T0));
        Assert.Equal([queue], For(await listener.DrainAsync(), queue));

        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "bob", Job(queue), T0, transaction));
        Assert.Equal([queue], For(await listener.DrainAsync(), queue));
        await transaction.CommitAsync();
        Assert.Equal([queue, queue], For(await listener.DrainAsync(), queue));
    }

    [Fact]
    public async Task AWakeThatMeetsALiftInFlight_WaitsForTheLift_AndThenWakesNothing()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var drain = Control() with { Verb = ControlVerb.Drain };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(drain, null, T0));
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(waiting, T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(drain.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var wake = store.WakeWhileActiveAsync(drain.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)).AsTask();
        Assert.NotSame(wake, await Task.WhenAny(wake, Task.Delay(TimeSpan.FromMilliseconds(500))));
        await transaction.CommitAsync();

        Assert.Equal(ControlWakeResult.ControlEnded, await wake);
        Assert.Equal(T0.AddDays(30), (await store.GetJobAsync(waiting.JobId))!.DueTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelThatMeetsALiftInFlight_WaitsForTheLift_AndThenCancelsNothing(bool ofTheWorkflow)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var workflowId = Guid.NewGuid();
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [waiting] }, T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var cancelled = ofTheWorkflow
            ? store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, workflowId, T0.AddSeconds(2)).AsTask()
            : store.CancelJobWhileActiveAsync(cancel.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)).AsTask();
        Assert.NotSame(cancelled, await Task.WhenAny(cancelled, Task.Delay(TimeSpan.FromMilliseconds(500))));
        await transaction.CommitAsync();

        Assert.Equal(ControlCancelResult.ControlEnded, await cancelled);
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(waiting.JobId))!.State);
        Assert.Empty(await store.ListAuditRecordsAsync(waiting.JobId.ToString()));
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(3)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelSweepThatPausesAcrossTheLift_CancelsNothingAfterIt_AndTheRunGoesOn(bool ofTheExecution)
    {
        var host = await PostgresAgentHost.StartAsync(applicationName: "cancel-sweep-lift");
        var runId = await host.Agents.StartAsync<PostgresSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var delay = (await host.Agents.GetRunAsync(runId))!.Wait!;
        var waiting = Assert.Single((await host.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel,
            Scope = ofTheExecution ? AgentControlScope.Execution(waiting.JobId) : AgentControlScope.Run(runId),
            Actor = "alice",
            Reason = "incident",
        });
        await using var connection = await OpenAsync();
        await using var pause = await HoldSweepAtRunIndexAsync(connection);

        var sweep = Task.Run(host.RunOneAsync);
        await PostgresTestDatabase.WaitForLockWaitAsync("cancel-sweep-lift");
        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob").AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        await pause.RollbackAsync();
        await sweep.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.AdvanceToAsync(delay.Until!.Value);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    [Fact]
    public async Task ACancelSweepAttemptThatFailsAfterItMarksTheRun_ThenTheLift_TheRetryStillEndsTheRunCancelled()
    {
        var host = await PostgresAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<PostgresSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var waiting = Assert.Single((await host.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel,
            Scope = AgentControlScope.Run(runId),
            Actor = "alice",
            Reason = "incident",
        });
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, FailUpdatesOf(waiting.JobId));
        try
        {
            await host.AdvanceAsync(TimeSpan.Zero);
        }
        finally
        {
            await ExecuteAsync(connection, "DROP TRIGGER fail_updates ON backwave.jobs; DROP FUNCTION backwave.fail_updates()");
        }
        Assert.Equal(JobState.Scheduled, (await host.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.True(await IsMarkedAsync(connection, runId));

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(JobState.Cancelled, (await host.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    private static NewControl Control() => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = ControlScopeKind.Attribute,
        ScopeKey = "tenant",
        ScopeValue = "acme",
        Verb = ControlVerb.Disable,
        Actor = "alice",
        Reason = "incident",
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "controls-probe", "{}"u8.ToArray(), queue, T0);

    private static IReadOnlyList<string> For(IReadOnlyList<string> hints, string queue)
        => hints.Where(hint => hint == queue).ToArray();

    private static async Task<NpgsqlTransaction> HoldSweepAtRunIndexAsync(NpgsqlConnection connection)
    {
        var hold = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("LOCK TABLE backwave.agent_run_attributes IN ACCESS EXCLUSIVE MODE", connection, hold);
        await command.ExecuteNonQueryAsync();
        return hold;
    }

    /// <summary>A trigger that fails every update of job <paramref name="jobId"/>, as a database that stops answering would.</summary>
    private static string FailUpdatesOf(Guid jobId) =>
        $"""
        CREATE FUNCTION backwave.fail_updates() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'the database did not answer'; END $$;
        CREATE TRIGGER fail_updates BEFORE UPDATE ON backwave.jobs FOR EACH ROW WHEN (OLD.job_id = '{jobId}') EXECUTE FUNCTION backwave.fail_updates();
        """;

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> IsMarkedAsync(NpgsqlConnection connection, Guid workflowId)
    {
        await using var command = new NpgsqlCommand("SELECT cancelled_at IS NOT NULL FROM backwave.workflows WHERE workflow_id = @id", connection);
        command.Parameters.AddWithValue("id", workflowId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
