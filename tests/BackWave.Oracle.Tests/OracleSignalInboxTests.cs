using System.Collections.Concurrent;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The Oracle signal inbox beyond the Conformance clauses: a post that wakes a waiting successor sends its queue a
/// DBMS_ALERT wake-up hint with the commit, a post whose segment a purge deleted after the post read it ends the run
/// instead of failing on the foreign key, and the retention sweep never waits on an open post and leaves no inbox
/// row behind. Each test uses its own queue, so a hint from anything else on the alert cannot pass for its own.
/// </summary>
[Collection("oracle")]
public sealed class OracleSignalInboxTests
{
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // How long a "no hint" case waits, the same window the other hint tests give the alert.
    private static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);

    // Longer than any call here takes when it does not wait on a lock.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task APostThatWakesAWaitingSuccessor_SendsItsQueueOneHint_OnItsOwnCommit()
    {
        var store = await HintedStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var sink = await HintSink.StartAsync(store);

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1)));

        // DBMS_ALERT merges signals that arrive before the waiter reads, so the quiet window only catches a repeat
        // that arrives after the first.
        await sink.WaitForAsync(queue);
        await Task.Delay(QuietWindow);
        Assert.Equal([queue], sink.For(queue));
    }

    [Fact]
    public async Task APostInACallerTransaction_SendsTheHintWithTheCallersCommit()
    {
        var store = await HintedStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var sink = await HintSink.StartAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1), transaction));
        await Task.Delay(QuietWindow);
        Assert.Empty(sink.For(queue));
        await transaction.CommitAsync();

        await sink.WaitForAsync(queue);
        Assert.Equal([queue], sink.For(queue));
    }

    // A node on the previous schema version purges the segment between the post's read and its insert: it deletes
    // the jobs and then the empty workflows row, and knows nothing of the inbox.
    [Fact]
    public async Task APostWhoseSegmentAPurgeDeletedAfterItsRead_IsRunEnded_AndStoresNothing()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        var racing = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "signal-post" ? OlderNodePurgeAsync(workflowId) : Task.CompletedTask,
        });

        Assert.Equal(SignalPostResult.RunEnded, await racing.PostSignalAsync(Signal(workflowId, "late"), T0));

        Assert.Null(await store.GetWorkflowAsync(workflowId));
        Assert.Empty(await store.ListRunSignalsAsync(workflowId, WaitKey));
    }

    [Fact]
    public async Task TheSweep_SkipsARunUnderAnOpenPostWithoutWaiting_AndClearsItAndItsInboxRowAfterTheCommit()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "committed"), T0));
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask().WaitAsync(NoWait));
        Assert.Single(await store.ListSignalsAsync(workflowId));
        await transaction.CommitAsync();
        Assert.Equal(2, (await store.ListSignalsAsync(workflowId)).Count);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        Assert.Equal(0, await InboxRowsAsync(workflowId));
    }

    // The run's first post creates its inbox row, and the sweep must see that row to skip the run. Had the sweep
    // taken the segment, its delete would wait for the open post's signal insert, and the append below would wait
    // for the sweep's lock on the segment: a deadlock.
    [Fact]
    public async Task TheSweep_SkipsARunWhoseFirstPostIsOpen_SoThePostsTransactionCanStillAppend()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(0, await InboxRowsAsync(workflowId));
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "first"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        var sweep = Task.Run(async () => await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        await Task.WhenAny(sweep, Task.Delay(TimeSpan.FromMilliseconds(500)));
        var member = Member(UniqueQueue(), T0.AddDays(1));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [member], IsAppend = true }, T0, transaction).AsTask().WaitAsync(NoWait));
        await transaction.CommitAsync();

        Assert.Equal(1, await sweep.WaitAsync(NoWait));
        Assert.Single(await store.ListSignalsAsync(workflowId));
        Assert.NotNull(await store.GetJobAsync(member.JobId));
    }

    [Fact]
    public async Task AnInboxRowWithNoWorkflow_IsDeletedByTheNextSweep()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var unknown = Guid.NewGuid();
        await using (var connection = await OpenAsync())
        {
            await using var transaction = connection.BeginTransaction();
            Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(unknown, "late"), T0, transaction));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await InboxRowsAsync(unknown));

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10);

        Assert.Equal(0, await InboxRowsAsync(unknown));
    }

    // A run whose slot held on the wait key and then succeeded, so its successor is Scheduled a day out on a queue of
    // its own.
    private static async Task<(Guid WorkflowId, string Queue)> WaitingSuccessorAsync(OracleJobStore store)
    {
        var (workflowId, slot) = await LeaseSlotAsync(store);
        var queue = UniqueQueue();
        var request = new WaitRequest
        {
            WorkflowId = workflowId,
            SlotId = slot.JobId,
            WaitKey = WaitKey,
            Successor = Member(queue, T0.AddDays(1)) with { Parents = [slot.JobId] },
        };
        Assert.IsType<WaitDecision.Held>(await store.DecideAsync(request, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(request.Successor.JobId))!.State);
        return (workflowId, queue);
    }

    private static async Task<(Guid WorkflowId, JobRecord Slot)> LeaseSlotAsync(OracleJobStore store)
    {
        var workflowId = Guid.NewGuid();
        var queue = UniqueQueue();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Member(queue, T0)] }, T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        return (workflowId, slot);
    }

    private static async Task<OracleJobStore> HintedStoreAsync()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        await OracleTestDatabase.EnsureAlertAccessAsync();
        return new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            EnableWakeUpHints = true,
        });
    }

    private static async Task OlderNodePurgeAsync(Guid workflowId)
    {
        await using var connection = await OpenAsync();
        await using var purge = new OracleCommand(
            """
            BEGIN
                DELETE FROM backwave.jobs WHERE workflow_id = :id;
                DELETE FROM backwave.workflows WHERE workflow_id = :id;
            END;
            """,
            connection) { BindByName = true };
        purge.Parameters.Add(Raw("id", workflowId));
        await purge.ExecuteNonQueryAsync();
    }

    private static async Task<long> InboxRowsAsync(Guid runId)
    {
        await using var connection = await OpenAsync();
        await using var count = new OracleCommand("SELECT COUNT(*) FROM backwave.agent_inboxes WHERE run_id = :runId", connection)
        {
            BindByName = true,
        };
        count.Parameters.Add(Raw("runId", runId));
        return Convert.ToInt64(await count.ExecuteScalarAsync());
    }

    private static NewJob Member(string queue, DateTimeOffset dueTime)
        => new(Guid.NewGuid(), "inbox-probe", "{}"u8.ToArray(), queue, dueTime);

    private static string UniqueQueue() => $"inbox-{Guid.NewGuid():N}";

    private static SignalPost Signal(Guid workflowId, string dedupeKey) => new()
    {
        RunId = workflowId,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = WaitKey,
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };

    private static OracleParameter Raw(string name, Guid value)
        => new(name, OracleDbType.Raw) { Size = 16, Value = value.ToByteArray() };

    private static async Task<OracleConnection> OpenAsync()
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// Records every hint the store's own DBMS_ALERT subscription delivers. A signal sent before the waiter
    /// registers is lost, so StartAsync returns only once a probe hint has come through.
    /// </summary>
    private sealed class HintSink : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _hints = new();
        private IAsyncDisposable? _subscription;

        public static async Task<HintSink> StartAsync(OracleJobStore store)
        {
            var sink = new HintSink();
            sink._subscription = await store.SubscribeAsync(sink._hints.Enqueue);

            // A due enqueue on a probe queue signals; repeat it until the waiter is registered and sees one.
            var probeQueue = UniqueQueue();
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var now = DateTimeOffset.UtcNow;
                await store.EnqueueAsync(Member(probeQueue, now), now);
                for (var i = 0; i < 10; i++)
                {
                    if (sink.For(probeQueue).Count > 0)
                    {
                        return sink;
                    }
                    await Task.Delay(50);
                }
            }
            await sink.DisposeAsync();
            Assert.Fail("the DBMS_ALERT subscription never delivered the probe hint");
            return sink;
        }

        public IReadOnlyList<string> For(string queue) => _hints.Where(hint => hint == queue).ToArray();

        public async Task WaitForAsync(string queue)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (For(queue).Count > 0)
                {
                    return;
                }
                await Task.Delay(25);
            }
            Assert.Fail($"Timed out waiting for a wake hint on {queue}");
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
