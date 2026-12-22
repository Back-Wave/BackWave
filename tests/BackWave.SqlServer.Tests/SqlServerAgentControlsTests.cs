using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerAgentControlsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ConcurrentAppliesOfOneId_ApplyItOnce_AndTheRestAreAlreadyPresent()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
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
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var existing = Job("default");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(existing, T0));
        var (rejected, kept) = (Control(), Control());
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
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
    public async Task AControlsJobWithATagLongerThanItsColumn_IsRefused_AndNothingIsWritten()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var control = Control();
        var job = Job("default") with { Tags = JobTags.Empty.WithTag("tenant", new string('a', 201)) };

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ApplyControlAsync(control, job, T0));

        Assert.Null(await store.GetControlAsync(control.ControlId));
        Assert.Null(await store.GetJobAsync(job.JobId));
        Assert.Equal(0, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task AWakeThatMeetsALiftInFlight_WaitsForTheLift_AndThenWakesNothing()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var drain = Control() with { Verb = ControlVerb.Drain };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(drain, null, T0));
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(waiting, T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(drain.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var wake = Task.Run(async () => await store.WakeWhileActiveAsync(drain.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, wake);
        await transaction.CommitAsync();

        Assert.Equal(ControlWakeResult.ControlEnded, await wake.WaitAsync(NoWait));
        Assert.Equal(T0.AddDays(30), (await store.GetJobAsync(waiting.JobId))!.DueTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelThatMeetsALiftInFlight_WaitsForTheLift_AndThenCancelsNothing(bool ofTheWorkflow)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var workflowId = Guid.NewGuid();
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [waiting] }, T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var cancelled = ofTheWorkflow
            ? Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, workflowId, T0.AddSeconds(2)))
            : Task.Run(async () => await store.CancelJobWhileActiveAsync(cancel.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, cancelled);
        await transaction.CommitAsync();

        Assert.Equal(ControlCancelResult.ControlEnded, await cancelled.WaitAsync(NoWait));
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(waiting.JobId))!.State);
        Assert.Empty(await store.ListAuditRecordsAsync(waiting.JobId.ToString()));
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(3)));
    }

    [Fact]
    public async Task AMarkThatMeetsALiftInFlight_IsCancelledOnlyForAWorkflowMarkedBeforeIt()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var (marked, unmarked) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var workflowId in new[] { marked, unmarked })
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")] }, T0));
        }
        Assert.Equal(ControlCancelResult.Cancelled, await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(1)));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(2), transaction));

        var again = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(3)));
        var late = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, unmarked, T0.AddSeconds(3)));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, again, late);
        await transaction.CommitAsync();

        Assert.Equal(ControlCancelResult.Cancelled, await again.WaitAsync(NoWait));
        Assert.Equal(ControlCancelResult.ControlEnded, await late.WaitAsync(NoWait));
        Assert.Equal(
            WorkflowEnqueueResult.WorkflowCancelled,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = marked, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(4)));
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = unmarked, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(4)));
    }

    [Fact]
    public async Task AMarkWhileActive_HoldsItsControl_SoALiftWaitsForTheMarkToCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var workflowId in new[] { first, second })
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")] }, T0));
        }
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var holdWorkflow = new SqlCommand(
            "UPDATE backwave.workflows SET name = name WHERE workflow_id = @id", connection, transaction))
        {
            holdWorkflow.Parameters.AddWithValue("id", first);
            Assert.Equal(1, await holdWorkflow.ExecuteNonQueryAsync());
        }

        var mark = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, first, T0.AddSeconds(1)));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, mark);
        var lift = Task.Run(async () => await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(2)));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, mark, lift);
        var late = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, second, T0.AddSeconds(3)));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, mark, lift, late);
        await transaction.CommitAsync();

        Assert.Equal(ControlCancelResult.Cancelled, await mark.WaitAsync(NoWait));
        Assert.Equal(ControlLiftResult.Lifted, await lift.WaitAsync(NoWait));
        Assert.Equal(ControlCancelResult.ControlEnded, await late.WaitAsync(NoWait));
    }

    // Under RCSI a plain read takes no lock, so the sweep pauses where it first locks: the control row, which the lift
    // holds in a transaction the test keeps open.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelSweepThatPausesAcrossTheLift_CancelsNothingAfterIt_AndTheRunGoesOn(bool ofTheExecution)
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSleeperAgent, NapState>(new NapState("start"));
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
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var lift = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await host.Store.LiftControlAsync(cancel.ControlId, "bob", null, host.GetUtcNow(), lift));

        var sweep = Task.Run(host.RunOneAsync);
        await SqlServerLockWaits.UntilBlockedByAsync(connection, sweep);
        await lift.CommitAsync();
        await sweep.WaitAsync(NoWait);

        Assert.Equal(AgentRunStatus.Waiting, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.AdvanceToAsync(delay.Until!.Value);
        Assert.Equal(AgentRunStatus.Completed, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    [Fact]
    public async Task ACancelSweepAttemptThatFailsAfterItMarksTheRun_ThenTheLift_TheRetryStillEndsTheRunCancelled()
    {
        var host = await SqlServerAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<SqlServerSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var waiting = Assert.Single((await host.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel,
            Scope = AgentControlScope.Run(runId),
            Actor = "alice",
            Reason = "incident",
        });
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await ExecuteAsync(connection, FailUpdatesOf(waiting.JobId));
        try
        {
            await host.AdvanceAsync(TimeSpan.Zero);
        }
        finally
        {
            await ExecuteAsync(connection, "ALTER TABLE backwave.jobs DROP CONSTRAINT bw_test_fail_updates");
        }
        Assert.Equal(JobState.Scheduled, (await host.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.True(await IsMarkedAsync(connection, runId));

        Assert.Equal(ControlLiftResult.Lifted, await host.Operator.LiftControlAsync(cancel.ControlId, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(JobState.Cancelled, (await host.Store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    // SQL Server checks a constraint only on an update of a column it names, so it names state. NOCHECK leaves the
    // row in place. The trigger Postgres and Oracle use would refuse every OUTPUT update of jobs.
    // SqlClient's pool keeps a session's isolation level from its previous user, and the control reads run outside a
    // transaction. On a session that application code left at READ UNCOMMITTED, a plain read would see an apply that
    // has not committed, and a cache would keep its epoch.
    [Fact]
    public async Task TheControlReads_OnAPooledSessionLeftAtReadUncommitted_SeeOnlyCommittedControls()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var pooled = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString)
        {
            ApplicationName = $"read-uncommitted-{Guid.NewGuid():N}",
            MaxPoolSize = 1,
        }.ConnectionString;
        var store = new SqlServerJobStore(new SqlServerStoreOptions { ConnectionString = pooled });
        var committed = await store.ReadControlsAsync();
        await using (var earlier = new SqlConnection(pooled))
        {
            await earlier.OpenAsync();
            await ExecuteAsync(earlier, "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED");
        }
        var control = Control();
        await using var applying = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await applying.BeginTransactionAsync();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0, transaction));

        var read = await store.ReadControlsAsync();
        Assert.Equal((committed.Epoch, 0), (read.Epoch, read.Active.Count));
        Assert.Equal(committed.Epoch, await store.ReadControlEpochAsync());
        Assert.Null(await store.GetControlAsync(control.ControlId));
        await transaction.RollbackAsync();
    }

    private static string FailUpdatesOf(Guid jobId) =>
        $"ALTER TABLE backwave.jobs WITH NOCHECK ADD CONSTRAINT bw_test_fail_updates CHECK (job_id <> '{jobId:D}' OR state IN (0, 1))";

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> IsMarkedAsync(SqlConnection connection, Guid workflowId)
    {
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM backwave.workflows WHERE workflow_id = @id AND cancelled_at IS NOT NULL", connection);
        command.Parameters.AddWithValue("id", workflowId);
        return (int)(await command.ExecuteScalarAsync())! == 1;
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
}
