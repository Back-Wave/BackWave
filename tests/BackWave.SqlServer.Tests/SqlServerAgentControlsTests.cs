using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The SQL Server agent controls beyond the Conformance clauses. A wake, a mark, or a cancel while active reads the
/// control row with the active filter under a shared lock held to its commit, and a lift updates the row. So a lift in
/// flight makes the check wait and then find the control lifted, and a lift that comes later waits for the write that
/// passed the check. The races below fail without the lock.
/// </summary>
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
        await using var connection = await OpenAsync();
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

    // The job of a control write takes the store's enqueue bounds, so a tag longer than its column is refused, not
    // cut down to the column by the sized bind.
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
        await using var connection = await OpenAsync();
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
        await using var connection = await OpenAsync();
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

    // A mark is never undone, so a workflow marked before the lift reads as Cancelled from a mark that waited for
    // the lift, and a workflow the control had not reached reads as ControlEnded and is left unmarked.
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
        await using var connection = await OpenAsync();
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

    // The mark holds its control row from the check to its commit, so a lift that starts after the check waits for
    // the mark and takes effect after it. The test holds the workflow row, so the mark waits between its check and
    // its write. A second mark that comes after the lift queues behind the lift's request, holds nothing while it
    // waits, and then finds the control lifted, so the three never wait for each other in a cycle.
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
        await using var connection = await OpenAsync();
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

    private static async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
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
