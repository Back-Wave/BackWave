using System.Diagnostics;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Xunit.Abstractions;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The Oracle signal inbox beyond the Conformance clauses: a post that wakes a waiting successor sends its queue a
/// DBMS_ALERT wake-up hint with the commit, an open post holds its run's inbox row and never the workflows row, so an
/// append and the cancel mark never wait for it, while a delete of the segment does. A post whose segment a purge
/// deleted after the post read it ends the run instead of failing on the foreign key, and the retention sweep never
/// waits on an open post and leaves no inbox row behind. Each test uses its own queue, so a hint from anything else
/// on the alert cannot pass for its own.
/// </summary>
[Collection("oracle")]
public sealed class OracleSignalInboxTests(ITestOutputHelper output)
{
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Longer than any call here takes when it does not wait on a lock.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task APostThatWakesAWaitingSuccessor_SendsItsQueueOneHint_OnItsOwnCommit()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var sink = await OracleHintSink.StartAsync(store);

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1)));

        // DBMS_ALERT merges signals that arrive before the waiter reads, so the quiet window only catches a repeat
        // that arrives after the first.
        await sink.WaitForAsync(queue);
        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Equal([queue], sink.For(queue));
    }

    [Fact]
    public async Task APostInACallerTransaction_SendsTheHintWithTheCallersCommit()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var sink = await OracleHintSink.StartAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = connection.BeginTransaction();

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1), transaction));
        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Empty(sink.For(queue));
        await transaction.CommitAsync();

        await sink.WaitForAsync(queue);
        Assert.Equal([queue], sink.For(queue));
    }

    [Fact]
    public async Task AnOpenPost_NeverMakesAnAppendOrTheCancelMarkWait()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        var member = Member(UniqueQueue(), T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [member], IsAppend = true }, T0).AsTask().WaitAsync(NoWait));
        Assert.True(await store.MarkWorkflowCancelledAsync(workflowId, T0).AsTask().WaitAsync(NoWait));
        await transaction.CommitAsync();

        Assert.Single(await store.ListSignalsAsync(workflowId));
        Assert.NotNull(await store.GetJobAsync(member.JobId));
    }

    // Oracle has no shared row lock, so the post must lock a row of its own: the run's inbox row. Another session
    // can lock the workflows row at once and cannot lock the inbox row, and a second post of the run waits for the
    // first to commit.
    [Fact]
    public async Task AnOpenPost_LocksTheRunsInboxRow_NotTheWorkflowRow_SoASecondPostOfTheRunWaits()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        await using (var other = await OracleTestDatabase.OpenAsync())
        {
            await using var probe = other.BeginTransaction();
            Assert.Equal(1, await LockNowaitAsync(other, probe, "SELECT workflow_id FROM backwave.workflows WHERE workflow_id = :id", workflowId));
            var busy = await Assert.ThrowsAsync<OracleException>(
                () => LockNowaitAsync(other, probe, "SELECT run_id FROM backwave.agent_inboxes WHERE run_id = :id", workflowId));
            Assert.Equal(54, busy.Number);
            await probe.RollbackAsync();
        }

        var second = Task.Run(async () => await store.PostSignalAsync(Signal(workflowId, "second"), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, second);
        await transaction.CommitAsync();
        Assert.Equal(SignalPostResult.Posted, await second.WaitAsync(NoWait));
        Assert.Equal(["open", "second"], (await store.ListSignalsAsync(workflowId)).Select(s => s.DedupeKey));
    }

    // The post's signal insert is its only tie to the segment. Oracle makes a delete of the parent row wait for an
    // uncommitted child row that its cascade must delete, so a purge that took the segment cannot delete it under the
    // open post; the delete then removes the committed signal with the segment.
    [Fact]
    public async Task ASegmentDelete_WaitsForAnOpenPost_ThenCascadesItsSignalAway()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        var clock = Stopwatch.StartNew();
        var delete = Task.Run(async () =>
        {
            await using var other = await OracleTestDatabase.OpenAsync();
            await using var command = new OracleCommand("DELETE FROM backwave.workflows WHERE workflow_id = :id", other) { BindByName = true };
            command.Parameters.Add(Raw("id", workflowId));
            var deleted = await command.ExecuteNonQueryAsync();
            return (Deleted: deleted, Waited: clock.Elapsed);
        });
        await OracleLockWaits.UntilBlockedByAsync(connection, delete);
        var committedAt = clock.Elapsed;
        await transaction.CommitAsync();

        var (deleted, waited) = await delete.WaitAsync(NoWait);
        output.WriteLine($"The segment delete waited {waited.TotalMilliseconds:F0} ms; the post committed at {committedAt.TotalMilliseconds:F0} ms.");
        Assert.Equal(1, deleted);
        Assert.True(waited >= committedAt, $"The delete returned at {waited} ms, before the post committed at {committedAt} ms.");
        Assert.Empty(await store.ListRunSignalsAsync(workflowId, WaitKey));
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
            FaultHook = (name, _) => name == "signal-post" ? OracleTestDatabase.OlderNodePurgeAsync(workflowId) : Task.CompletedTask,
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
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask().WaitAsync(NoWait));
        Assert.Single(await store.ListSignalsAsync(workflowId));
        await transaction.CommitAsync();
        Assert.Equal(2, (await store.ListSignalsAsync(workflowId)).Count);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        Assert.Equal(0, await OracleTestDatabase.InboxRowsAsync(workflowId));
    }

    // The run's first post creates its inbox row, and the sweep must see that row to skip the run. Had the sweep
    // taken the segment, its delete would wait for the open post's signal insert, and the append below would wait
    // for the sweep's lock on the segment: a deadlock.
    [Fact]
    public async Task TheSweep_SkipsARunWhoseFirstPostIsOpen_SoThePostsTransactionCanStillAppend()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(0, await OracleTestDatabase.InboxRowsAsync(workflowId));
        await using var connection = await OracleTestDatabase.OpenAsync();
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
        await using (var connection = await OracleTestDatabase.OpenAsync())
        {
            await using var transaction = connection.BeginTransaction();
            Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(unknown, "late"), T0, transaction));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await OracleTestDatabase.InboxRowsAsync(unknown));

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10);

        Assert.Equal(0, await OracleTestDatabase.InboxRowsAsync(unknown));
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

    // Locks the row the query names with NOWAIT in the probe's transaction, and returns how many rows it locked.
    private static async Task<int> LockNowaitAsync(OracleConnection connection, OracleTransaction transaction, string query, Guid id)
    {
        await using var command = new OracleCommand($"{query} FOR UPDATE NOWAIT", connection) { BindByName = true, Transaction = transaction };
        command.Parameters.Add(Raw("id", id));
        var locked = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            locked++;
        }
        return locked;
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
}
