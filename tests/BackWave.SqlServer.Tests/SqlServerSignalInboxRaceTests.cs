using System.Data;
using System.Diagnostics;
using BackWave.Conformance;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using static BackWave.SqlServer.Tests.SqlServerSignalInboxTests;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerSignalInboxRaceTests(ITestOutputHelper output)
{
    private const int LockTimeout = 1222;
    private const int SnapshotUpdateConflict = 3960;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task AnOpenPost_BlocksNeitherAnAppendToItsSegment_NorTheReleaseOfAControlHold()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        var successor = Member(slot.Queue, T0.AddDays(1));
        Assert.IsType<WaitDecision.Held>(await store.HoldAsync(
            new ControlHoldRequest
            {
                WorkflowId = workflowId,
                SlotId = slot.JobId,
                Attempt = slot.Attempt,
                Successor = successor with { Parents = [slot.JobId] },
                Reason = HoldReason.Paused,
                ControlId = Guid.NewGuid(),
            },
            T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        var appended = Member(UniqueQueue(), T0) with { Parents = [slot.JobId] };
        Assert.Equal(WorkflowEnqueueResult.Ok, await SqlServerLockWaits.WithoutWaitingOnAsync(connection, store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [appended], IsAppend = true }, T0).AsTask()));
        Assert.Equal(RescheduleResult.Rescheduled, await SqlServerLockWaits.WithoutWaitingOnAsync(
            connection, store.RescheduleAsync(successor.JobId, T0, "operator", T0).AsTask()));

        await transaction.CommitAsync();
        Assert.Equal(T0, (await store.GetJobAsync(successor.JobId))!.DueTime);
        Assert.NotNull(await store.GetJobAsync(appended.JobId));
    }

    // The cascade waits, with a key-range lock on agent_signals, for the signal row that the post inserted and has not
    // committed.
    [Fact]
    public async Task ASegmentDelete_WaitsForAnOpenPostsSignalInsert_AndItsCascadeThenRemovesTheSignal()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        await using var deleting = await SqlServerTestDatabase.OpenAsync();
        var clock = Stopwatch.StartNew();
        var delete = Task.Run(async () =>
        {
            await using var command = new SqlCommand(
                "DELETE FROM backwave.jobs WHERE workflow_id = @id; DELETE FROM backwave.workflows WHERE workflow_id = @id", deleting);
            command.Parameters.AddWithValue("id", workflowId);
            await command.ExecuteNonQueryAsync();
            return clock.Elapsed;
        });
        await SqlServerLockWaits.UntilBlockedByAsync(connection, delete);
        var blockedAt = clock.Elapsed;
        var wait = await LockWaitOfAsync(deleting.ServerProcessId);
        Assert.StartsWith("agent_signals ", wait);
        await Task.Delay(TimeSpan.FromSeconds(1));
        var commitAt = clock.Elapsed;
        await transaction.CommitAsync();
        var doneAt = await delete.WaitAsync(NoWait);

        Assert.Null(await store.GetWorkflowAsync(workflowId));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        output.WriteLine(
            $"The segment delete waited on {wait}. It was blocked {blockedAt.TotalMilliseconds:F0} ms after it started, " +
            $"the post committed at {commitAt.TotalMilliseconds:F0} ms, and the delete finished at {doneAt.TotalMilliseconds:F0} ms, " +
            $"{(doneAt - commitAt).TotalMilliseconds:F0} ms after the commit: a wait of {(doneAt - blockedAt).TotalMilliseconds:F0} ms.");
    }

    [Theory]
    [InlineData("post a signal to an ended run")]
    [InlineData("hold a slot of an ended run")]
    [InlineData("deny a signal of an ended run")]
    [InlineData("expire no signal")]
    [InlineData("set a budget of an ended run")]
    [InlineData("continue an ended run")]
    public async Task AnInboxWriteThatKeepsNothing_HoldsTheRunsInboxRow_UntilTheCallerCommits(string write)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await WriteNothingAsync(store, write, runId, transaction);

        await AssertTheInboxRowIsHeldUntilTheCommitAsync(runId, transaction);
    }

    [Fact]
    public async Task AnInboxWriteThatFails_HoldsTheRunsInboxRow_UntilTheCallerCommits()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        var failing = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "signal-post" ? throw new FaultInjectedException(name) : Task.CompletedTask,
        });
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await failing.PostSignalAsync(Signal(workflowId, "failing"), T0, transaction));

        await AssertTheInboxRowIsHeldUntilTheCommitAsync(workflowId, transaction);
        Assert.Empty(await store.ListSignalsAsync(workflowId));
    }

    // The take of the run's inbox row writes a row that changed after a SNAPSHOT transaction began, so SQL Server ends
    // that transaction with an update conflict. The other isolation levels read the latest committed rows.
    // A SNAPSHOT transaction's snapshot begins at its first read, not at BEGIN TRAN, so the caller reads once before the
    // other post commits.
    [Theory]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task APostInACallersTransaction_FailsOnlyUnderSnapshot_WhenAnotherPostOfTheRunCommittedAfterItBegan(IsolationLevel level)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "first"), T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(level);
        await using (var firstRead = new SqlCommand("SELECT count(*) FROM backwave.workflows WHERE workflow_id = @id", connection, transaction))
        {
            firstRead.Parameters.AddWithValue("id", workflowId);
            Assert.Equal(1, (int)(await firstRead.ExecuteScalarAsync())!);
        }
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "second"), T0));

        if (level == IsolationLevel.Snapshot)
        {
            var conflict = await Assert.ThrowsAsync<SqlException>(
                async () => await store.PostSignalAsync(Signal(workflowId, "third"), T0, transaction));
            Assert.Equal(SnapshotUpdateConflict, conflict.Number);
            Assert.Null(transaction.Connection);
            Assert.Equal(["first", "second"], (await store.ListSignalsAsync(workflowId)).Select(s => s.DedupeKey));
        }
        else
        {
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "third"), T0, transaction));
            await transaction.CommitAsync();
            Assert.Equal(["first", "second", "third"], (await store.ListSignalsAsync(workflowId)).Select(s => s.DedupeKey));
        }
    }

    // Under SERIALIZABLE a plain read locks the key range it read to the commit, so two posts to two runs whose reads
    // cover one range would each wait at the insert for the other's range.
    [Fact]
    public Task TwoPostsToTwoRunsInSerializableCallersTransactions_ThatBothReadBeforeEitherInserts_BothCommit()
        => TwoPostsToTwoRunsThatBothReadBeforeEitherInserts_BothCommitAsync(IsolationLevel.Serializable);

    // A guard, not a red test: REPEATABLE READ locks no key range, so this passes also when the post's reads take
    // locks.
    [Fact]
    public Task TwoPostsToTwoRunsInRepeatableReadCallersTransactions_ThatBothReadBeforeEitherInserts_BothCommit()
        => TwoPostsToTwoRunsThatBothReadBeforeEitherInserts_BothCommitAsync(IsolationLevel.RepeatableRead);

    private static async Task TwoPostsToTwoRunsThatBothReadBeforeEitherInserts_BothCommitAsync(IsolationLevel level)
    {
        var setup = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (first, _) = await LeaseSlotAsync(setup);
        var (second, _) = await LeaseSlotAsync(setup);
        foreach (var run in new[] { first, second })
        {
            Assert.Equal(0, await setup.ExpireSignalsAsync(run, "approve", long.MaxValue, T0));
        }
        var arrived = 0;
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, cancellationToken) =>
            {
                if (name == "signal-post")
                {
                    if (Interlocked.Increment(ref arrived) == 2)
                    {
                        bothRead.TrySetResult();
                    }
                    await bothRead.Task.WaitAsync(NoWait, cancellationToken);
                }
            },
        });

        var posts = await Task.WhenAll(PostAsync(first), PostAsync(second)).WaitAsync(NoWait * 2);

        Assert.Equal([SignalPostResult.Posted, SignalPostResult.Posted], posts);

        async Task<SignalPostResult> PostAsync(Guid workflowId)
        {
            await Task.Yield();
            await using var connection = await SqlServerTestDatabase.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(level);
            var result = await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction);
            await transaction.CommitAsync();
            return result;
        }
    }

    // SQL Server ignores trailing spaces in every string comparison, also under the binary collation that tells the
    // cases apart.
    private static readonly string[] Tenants = ["tenant=Acme", "tenant=acme", "tenant=acme "];

    [Fact]
    public async Task WaitKeysThatDifferInCaseOrByATrailingSpace_AreDifferentKeys_ToTheListTheClaimAndTheExpiry()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slots) = await LeaseSlotsAsync(store, 1);
        foreach (var (tenant, i) in Tenants.Select((tenant, i) => (tenant, i)))
        {
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, $"signal {i}", tenant), T0));
        }

        foreach (var tenant in Tenants)
        {
            Assert.Equal([tenant], (await store.ListRunSignalsAsync(workflowId, tenant)).Select(s => s.WaitKey));
        }
        var claimed = Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(workflowId, slots[0], Tenants[1]), T0));
        Assert.Equal(Tenants[1], claimed.Signal.WaitKey);
        Assert.Equal(1, await store.ExpireSignalsAsync(workflowId, Tenants[2], long.MaxValue, T0));
        Assert.Equal(
            [(Tenants[0], null, null), (Tenants[1], SignalDisposition.Consumed, null), (Tenants[2], null, T0)],
            (await store.ListSignalsAsync(workflowId)).Select(s => (s.WaitKey, s.Disposition, s.ExpiresAt)));
    }

    [Fact]
    public async Task DedupeKeysThatDifferInCaseOrByATrailingSpace_AreDifferentKeys_PendingAndTaken()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slots) = await LeaseSlotsAsync(store, Tenants.Length);
        foreach (var tenant in Tenants)
        {
            Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, tenant), T0));
        }

        foreach (var slot in slots)
        {
            Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(workflowId, slot, "approve"), T0));
        }
        foreach (var tenant in Tenants)
        {
            Assert.Equal(SignalPostResult.AlreadyPresent, await store.PostSignalAsync(Signal(workflowId, tenant), T0));
        }
        Assert.Equal(Tenants, (await store.ListSignalsAsync(workflowId)).Select(s => s.DedupeKey));
    }

    private static async Task WriteNothingAsync(SqlServerJobStore store, string write, Guid runId, SqlTransaction transaction)
    {
        switch (write)
        {
            case "post a signal to an ended run":
                Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(runId, "late"), T0, transaction));
                break;
            case "hold a slot of an ended run":
                Assert.IsType<WaitDecision.RunEnded>(await store.HoldAsync(
                    new ControlHoldRequest
                    {
                        WorkflowId = runId,
                        SlotId = Guid.NewGuid(),
                        Attempt = 1,
                        Successor = Member(UniqueQueue(), T0),
                        Reason = HoldReason.Paused,
                        ControlId = Guid.NewGuid(),
                    },
                    T0, transaction));
                break;
            case "deny a signal of an ended run":
                Assert.Equal(SignalDenyResult.NotLive, await store.DenySignalAsync(runId, Guid.NewGuid(), Guid.NewGuid(), T0, transaction));
                break;
            case "expire no signal":
                Assert.Equal(0, await store.ExpireSignalsAsync(runId, "approve", long.MaxValue, T0, transaction));
                break;
            case "set a budget of an ended run":
                Assert.Equal(BudgetSetResult.NotFound, await store.SetBudgetAsync(
                    new NewBudget { BudgetKey = "run", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10, WorkflowId = runId },
                    null, T0, transaction));
                break;
            case "continue an ended run":
                Assert.Equal(WorkflowEnqueueResult.WorkflowNotFound, await store.ContinueRunAsync(
                    new RunContinuation
                    {
                        RunId = runId,
                        From = runId,
                        Segment = new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [Member(UniqueQueue(), T0)] },
                        Attributes = [],
                        States = [],
                        OutputAddress = new byte[StateBlobAddress.Length],
                        Output = "output"u8.ToArray(),
                    },
                    T0, transaction));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    private static async Task AssertTheInboxRowIsHeldUntilTheCommitAsync(Guid runId, SqlTransaction transaction)
    {
        const string LockInbox = "SELECT run_id FROM backwave.agent_inboxes WITH (UPDLOCK, ROWLOCK) WHERE run_id = @id";
        await using var other = await SqlServerTestDatabase.OpenAsync();
        await using var probe = (SqlTransaction)await other.BeginTransactionAsync();
        var busy = await Assert.ThrowsAsync<SqlException>(() => LockNowaitAsync(other, probe, LockInbox, runId));
        Assert.Equal(LockTimeout, busy.Number);

        await transaction.CommitAsync();

        Assert.Equal(1, await LockNowaitAsync(other, probe, LockInbox, runId));
    }

    private static async Task<string> LockWaitOfAsync(int session)
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) OBJECT_NAME(p.object_id) + N' ' + l.request_mode + N' on ' + l.resource_type + N' ' + RTRIM(l.resource_description)
            FROM sys.dm_tran_locks l
            JOIN sys.partitions p ON p.hobt_id = l.resource_associated_entity_id
            WHERE l.request_session_id = @session AND l.request_status = N'WAIT'
            """,
            connection);
        command.Parameters.AddWithValue("session", session);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AllowSnapshotIsolationAsync()
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var command = new SqlCommand(
            """
            IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) = 0
                ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(Guid WorkflowId, List<JobRecord> Slots)> LeaseSlotsAsync(SqlServerJobStore store, int count)
    {
        var workflowId = Guid.NewGuid();
        var queue = UniqueQueue();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [.. Enumerable.Range(0, count).Select(_ => Member(queue, T0))] }, T0));
        var slots = await store.ClaimAsync(new ClaimRequest("w1", [queue], count, TimeSpan.FromMinutes(5), T0));
        Assert.Equal(count, slots.Count);
        return (workflowId, [.. slots]);
    }

    private static WaitRequest Wait(Guid workflowId, JobRecord slot, string waitKey) => new()
    {
        WorkflowId = workflowId,
        SlotId = slot.JobId,
        WaitKey = waitKey,
        Successor = Member(slot.Queue, T0.AddDays(1)) with { Parents = [slot.JobId] },
    };
}
