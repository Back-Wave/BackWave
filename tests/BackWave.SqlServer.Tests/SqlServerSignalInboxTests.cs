using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The SQL Server signal inbox beyond the Conformance clauses: an open post holds its run's inbox row and nothing on
/// the workflows row, so a second post of the run waits for it and another session can lock the workflows row at
/// once. A post whose segment a purge deleted ends the run instead of failing on the foreign key. The retention sweep
/// skips a run under an open post of the run without waiting on it or deadlocking with the post's transaction, and
/// leaves no inbox row behind.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerSignalInboxTests
{
    private const string WaitKey = "approve";
    private const int LockTimeout = 1222;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Longer than any call here takes when it does not wait on a lock, on a server that runs under emulation.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task AnOpenPost_LocksTheRunsInboxRow_NotTheWorkflowRow_SoASecondPostOfTheRunWaits()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        await using (var other = await SqlServerTestDatabase.OpenAsync())
        {
            await using var probe = (SqlTransaction)await other.BeginTransactionAsync();
            Assert.Equal(1, await LockNowaitAsync(other, probe, "SELECT workflow_id FROM backwave.workflows WITH (XLOCK, ROWLOCK) WHERE workflow_id = @id", workflowId));
            var busy = await Assert.ThrowsAsync<SqlException>(
                () => LockNowaitAsync(other, probe, "SELECT run_id FROM backwave.agent_inboxes WITH (UPDLOCK, ROWLOCK) WHERE run_id = @id", workflowId));
            Assert.Equal(LockTimeout, busy.Number);
            await probe.RollbackAsync();
        }

        var second = Task.Run(async () => await store.PostSignalAsync(Signal(workflowId, "second"), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, second);
        await transaction.CommitAsync();
        Assert.Equal(SignalPostResult.Posted, await second.WaitAsync(NoWait));
        Assert.Equal(["open", "second"], (await store.ListSignalsAsync(workflowId)).Select(s => s.DedupeKey));
    }

    // A node on the previous schema version purges the segment between the post's read and its insert: it deletes
    // the jobs and then the empty workflows row, and knows nothing of the inbox.
    [Fact]
    public async Task APostWhoseSegmentAPurgeDeletedAfterItsRead_IsRunEnded_AndStoresNothing()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        var racing = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "signal-post" ? SqlServerTestDatabase.OlderNodePurgeAsync(workflowId) : Task.CompletedTask,
        });

        Assert.Equal(SignalPostResult.RunEnded, await racing.PostSignalAsync(Signal(workflowId, "late"), T0));

        Assert.Null(await store.GetWorkflowAsync(workflowId));
        Assert.Empty(await store.ListRunSignalsAsync(workflowId, WaitKey));
    }

    // The sweep holds the run's inbox row from its first statement to its commit, so a post that comes after it waits
    // for the commit, then reads the segment gone and ends the run, with no foreign-key error.
    [Fact]
    public async Task APostThatLosesToTheSweep_WaitsForItsCommit_AndIsRunEnded()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "first"), T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        var pruned = new TaskCompletionSource();
        var commit = new TaskCompletionSource();
        var sweeping = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "workflow-prune")
                {
                    pruned.SetResult();
                    await commit.Task;
                }
            },
        });
        var sweep = sweeping.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask();
        await pruned.Task.WaitAsync(NoWait);

        var post = store.PostSignalAsync(Signal(workflowId, "late"), T0).AsTask();
        await SqlServerLockWaits.UntilWaitingOnALockAsync(post);
        commit.SetResult();

        Assert.Equal(1, await sweep.WaitAsync(NoWait));
        Assert.Equal(SignalPostResult.RunEnded, await post.WaitAsync(NoWait));
        Assert.Null(await store.GetWorkflowAsync(workflowId));
        Assert.Empty(await store.ListRunSignalsAsync(workflowId, WaitKey));
    }

    [Fact]
    public async Task TheSweep_SkipsARunUnderAnOpenPostWithoutWaiting_AndClearsItAndItsInboxRowAfterTheCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "committed"), T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        Assert.Equal(1, await SqlServerLockWaits.WithoutWaitingOnAsync(
            connection, store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask()));
        Assert.Single(await store.ListSignalsAsync(workflowId));
        await transaction.CommitAsync();
        Assert.Equal(2, (await store.ListSignalsAsync(workflowId)).Count);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        Assert.Equal(0, await SqlServerTestDatabase.InboxRowsAsync(workflowId));
    }

    // The run's first post inserts its inbox row in the caller's open transaction, and the sweep must see that row to
    // skip the run. Had the sweep taken the segment, its delete would wait for the open post's signal insert, and the
    // append below would wait for the sweep's lock on the segment: a deadlock. The caller's session volunteers as the
    // deadlock victim, so a deadlock fails the append with 1205 instead of replaying the sweep without a trace.
    [Fact]
    public async Task TheSweep_SkipsARunWhoseFirstPostIsOpen_SoThePostsTransactionCanStillAppend()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(0, await SqlServerTestDatabase.InboxRowsAsync(workflowId));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await VolunteerAsDeadlockVictimAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "first"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        var sweep = store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask();
        await SqlServerLockWaits.UntilDoneOrBlockedByAsync(connection, sweep);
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
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var unknown = Guid.NewGuid();
        await using (var connection = await SqlServerTestDatabase.OpenAsync())
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(unknown, "late"), T0, transaction));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await SqlServerTestDatabase.InboxRowsAsync(unknown));

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10);

        Assert.Equal(0, await SqlServerTestDatabase.InboxRowsAsync(unknown));
    }

    // The lowest deadlock priority, below the sweep's LOW, so of a deadlock with the sweep this session is the victim.
    internal static async Task VolunteerAsDeadlockVictimAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SET DEADLOCK_PRIORITY -10", connection);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task<(Guid WorkflowId, JobRecord Slot)> LeaseSlotAsync(SqlServerJobStore store)
    {
        var workflowId = Guid.NewGuid();
        var queue = UniqueQueue();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Member(queue, T0)] }, T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        return (workflowId, slot);
    }

    // SET LOCK_TIMEOUT 0 makes a lock request that would wait fail at once with 1222.
    internal static async Task<int> LockNowaitAsync(SqlConnection connection, SqlTransaction transaction, string query, Guid id)
    {
        await using var command = new SqlCommand($"SET LOCK_TIMEOUT 0; {query}", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        var locked = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            locked++;
        }
        return locked;
    }

    internal static NewJob Member(string queue, DateTimeOffset dueTime)
        => new(Guid.NewGuid(), "inbox-probe", "{}"u8.ToArray(), queue, dueTime);

    internal static string UniqueQueue() => $"inbox-{Guid.NewGuid():N}";

    internal static SignalPost Signal(Guid workflowId, string dedupeKey, string waitKey = WaitKey) => new()
    {
        RunId = workflowId,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = waitKey,
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };
}
