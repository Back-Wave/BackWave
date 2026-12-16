using BackWave.Pro.Agents;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The Oracle agent controls beyond the Conformance clauses. Oracle has no shared row lock, so a wake or a cancel
/// while active locks the control row FOR UPDATE with the active filter at the locking level; the races below
/// fail without it.
/// </summary>
[Collection("oracle")]
public sealed class OracleAgentControlsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConcurrentAppliesOfOneId_ApplyItOnce_AndTheRestAreAlreadyPresent()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var existing = Job("default");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(existing, T0));
        var (rejected, kept) = (Control(), Control());
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using (var transaction = (OracleTransaction)await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ApplyControlAsync(rejected, existing, T0, transaction));
            Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(kept, null, T0, transaction));
            await transaction.CommitAsync();
        }

        Assert.Null(await store.GetControlAsync(rejected.ControlId));
        Assert.Equal(1, (await store.GetControlAsync(kept.ControlId))!.Epoch);
        Assert.Equal(1, await store.ReadControlEpochAsync());
    }

    // DBMS_ALERT signals on the commit, so the lift's hint waits for the caller's commit.
    [Fact]
    public async Task TheJobOfAnApplyAndALift_SendsItsQueueAHint_WithTheCommit()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var queue = $"controls-{Guid.NewGuid():N}";
        var control = Control();
        await using var hints = await OracleHintSink.StartAsync(store);

        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, Job(queue), T0));
        await hints.WaitForAsync(queue, count: 1);

        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "bob", Job(queue), T0, transaction));
        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Single(hints.For(queue));
        await transaction.CommitAsync();
        await hints.WaitForAsync(queue, count: 2);
    }

    [Fact]
    public async Task AWakeThatMeetsALiftInFlight_WaitsForTheLift_AndThenWakesNothing()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var drain = Control() with { Verb = ControlVerb.Drain };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(drain, null, T0));
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(waiting, T0));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(drain.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var wake = Task.Run(async () => await store.WakeWhileActiveAsync(drain.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)));
        await OracleLockWaits.UntilBlockedByAsync(connection, wake);
        await transaction.CommitAsync();

        Assert.Equal(ControlWakeResult.ControlEnded, await wake.WaitAsync(NoWait));
        Assert.Equal(T0.AddDays(30), (await store.GetJobAsync(waiting.JobId))!.DueTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelThatMeetsALiftInFlight_WaitsForTheLift_AndThenCancelsNothing(bool ofTheWorkflow)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var workflowId = Guid.NewGuid();
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [waiting] }, T0));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var cancelled = ofTheWorkflow
            ? Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, workflowId, T0.AddSeconds(2)))
            : Task.Run(async () => await store.CancelJobWhileActiveAsync(cancel.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)));
        await OracleLockWaits.UntilBlockedByAsync(connection, cancelled);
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var (marked, unmarked) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var workflowId in new[] { marked, unmarked })
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")] }, T0));
        }
        Assert.Equal(ControlCancelResult.Cancelled, await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(1)));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(2), transaction));

        var again = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(3)));
        var late = Task.Run(async () => await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, unmarked, T0.AddSeconds(3)));
        await OracleLockWaits.UntilBlockedByAsync(connection, again, late);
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

    // An Oracle read never waits on a lock, so the sweep pauses where it first locks: the control row, which the
    // lift holds in a transaction the test keeps open.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelSweepThatPausesAcrossTheLift_CancelsNothingAfterIt_AndTheRunGoesOn(bool ofTheExecution)
    {
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleSleeperAgent, NapState>(new NapState("start"));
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
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var lift = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            ControlLiftResult.Lifted,
            await ((IAgentControlStore)host.Store).LiftControlAsync(cancel.ControlId, "bob", null, host.GetUtcNow(), lift));

        var sweep = Task.Run(host.RunOneAsync);
        await OracleLockWaits.UntilBlockedByAsync(connection, sweep);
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
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var waiting = Assert.Single((await host.Store.GetWorkflowAsync(runId))!.Members, slot => !slot.State.IsTerminal());
        var cancel = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel,
            Scope = AgentControlScope.Run(runId),
            Actor = "alice",
            Reason = "incident",
        });
        await using var connection = await OracleTestDatabase.OpenAsync();
        await ExecuteAsync(connection, FailUpdatesOf(waiting.JobId));
        try
        {
            await host.AdvanceAsync(TimeSpan.Zero);
        }
        finally
        {
            await ExecuteAsync(connection, "DROP TRIGGER backwave.fail_updates");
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

    /// <summary>A trigger that fails every update of job <paramref name="jobId"/>, as a database that stops answering would.</summary>
    private static string FailUpdatesOf(Guid jobId) =>
        $"""
        CREATE OR REPLACE TRIGGER backwave.fail_updates BEFORE UPDATE ON backwave.jobs FOR EACH ROW
        WHEN (OLD.job_id = HEXTORAW('{Convert.ToHexString(jobId.ToByteArray())}'))
        BEGIN
            RAISE_APPLICATION_ERROR(-20001, 'the database did not answer');
        END;
        """;

    private static async Task ExecuteAsync(OracleConnection connection, string sql)
    {
        await using var command = new OracleCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> IsMarkedAsync(OracleConnection connection, Guid workflowId)
    {
        await using var command = new OracleCommand(
            "SELECT COUNT(*) FROM backwave.workflows WHERE workflow_id = :id AND cancelled_at IS NOT NULL", connection);
        command.Parameters.Add("id", OracleDbType.Raw).Value = workflowId.ToByteArray();
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }
}
