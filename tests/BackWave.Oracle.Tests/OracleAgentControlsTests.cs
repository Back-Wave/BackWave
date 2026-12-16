using System.Collections.Concurrent;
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
        await using var connection = await OpenAsync();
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
        await OracleTestDatabase.CreateFreshStoreAsync();
        await OracleTestDatabase.EnsureAlertAccessAsync();
        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString, EnableWakeUpHints = true });
        var queue = $"controls-{Guid.NewGuid():N}";
        var control = Control();
        await using var hints = await HintSink.StartAsync(store);

        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, Job(queue), T0));
        await hints.WaitForAsync(queue, count: 1);

        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "bob", Job(queue), T0, transaction));
        await Task.Delay(HintSink.QuietWindow);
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
        await using var connection = await OpenAsync();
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
        await using var connection = await OpenAsync();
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
        await using var connection = await OpenAsync();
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

    // The assertions of the Conformance clause Clause_5_18_AgentControls_AMarkBeforeTheLift_StillReadsAsCancelledAfterIt.
    [Fact]
    public async Task AMarkBeforeTheLift_StillReadsAsCancelledAfterIt()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var cancel = Control() with { Verb = ControlVerb.Cancel, ScopeKind = ControlScopeKind.Level, ScopeKey = "run", ScopeValue = Guid.NewGuid().ToString("D") };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var (marked, unmarked) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var workflowId in new[] { marked, unmarked })
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job("default")] }, T0));
        }
        Assert.Equal(ControlCancelResult.Cancelled, await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(5)));
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(6)));

        foreach (var controlId in new[] { cancel.ControlId, Guid.NewGuid() })
        {
            Assert.Equal(ControlCancelResult.Cancelled, await store.MarkWorkflowCancelledWhileActiveAsync(controlId, marked, T0.AddSeconds(7)));
            Assert.Equal(ControlCancelResult.ControlEnded, await store.MarkWorkflowCancelledWhileActiveAsync(controlId, unmarked, T0.AddSeconds(7)));
        }

        Assert.Equal(
            WorkflowEnqueueResult.WorkflowCancelled,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = marked, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(8)));
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = unmarked, Members = [Job("default")], IsAppend = true }, T0.AddSeconds(8)));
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

    private static async Task<OracleConnection> OpenAsync()
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>The wake-up hints a store's DBMS_ALERT subscription delivers, kept in arrival order.</summary>
    private sealed class HintSink : IAsyncDisposable
    {
        // How long a "no hint yet" check waits for a hint that should not come.
        public static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);

        private readonly ConcurrentQueue<string> _hints = new();
        private IAsyncDisposable? _subscription;

        // A due enqueue on a probe queue signals; it repeats until the waiter is registered and sees one, so a
        // later signal is not lost to a waiter that is not yet listening.
        public static async Task<HintSink> StartAsync(OracleJobStore store)
        {
            var sink = new HintSink();
            sink._subscription = await store.SubscribeAsync(sink._hints.Enqueue);
            var probe = $"controls-probe-{Guid.NewGuid():N}";
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await store.EnqueueAsync(Job(probe), T0);
                for (var i = 0; i < 10; i++)
                {
                    if (sink.For(probe).Count > 0)
                    {
                        return sink;
                    }
                    await Task.Delay(50);
                }
            }
            await sink.DisposeAsync();
            Assert.Fail("The DBMS_ALERT subscription never delivered the probe hint.");
            return sink;
        }

        public IReadOnlyList<string> For(string queue) => [.. _hints.Where(hint => hint == queue)];

        public async Task WaitForAsync(string queue, int count)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (For(queue).Count < count)
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, $"Fewer than {count} wake hints reached {queue}.");
                await Task.Delay(25);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_subscription is not null)
            {
                await _subscription.DisposeAsync();
            }
        }
    }
}
