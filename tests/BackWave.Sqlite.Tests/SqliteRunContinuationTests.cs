using System.Collections.Concurrent;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteRunContinuationTests
{
    private const string SegmentQueue = "segment";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly byte[] StateAddress = Enumerable.Repeat((byte)1, StateBlobAddress.Length).ToArray();
    private static readonly byte[] OutputAddress = Enumerable.Repeat((byte)2, StateBlobAddress.Length).ToArray();

    [Fact]
    public async Task AContinue_PublishesTheQueueOfTheNewRoot_OnceAfterItsOwnCommit()
    {
        await using var temp = TempSqliteStore.Create();
        var runId = await StartRunAsync(temp.Store);
        var hints = new ConcurrentQueue<string>();
        await using var subscription = await temp.Store.SubscribeAsync(hints.Enqueue);

        Assert.Equal(WorkflowEnqueueResult.Ok, await temp.Store.ContinueRunAsync(Continuation(runId), T0));

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (hints.IsEmpty && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        await Task.Delay(WakeUpHints.QuietWindow);
        Assert.Equal([SegmentQueue], hints.ToArray());
    }

    [Fact]
    public async Task AContinueInACallerTransaction_PublishesNothing_EvenAfterTheCommit()
    {
        await using var temp = TempSqliteStore.Create();
        var runId = await StartRunAsync(temp.Store);
        var continuation = Continuation(runId);
        var hinted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = await temp.Store.SubscribeAsync(queue => hinted.TrySetResult(queue));

        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        await caller.OpenAsync();
        await using (var transaction = caller.BeginTransaction())
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await temp.Store.ContinueRunAsync(continuation, T0, transaction));
            await transaction.CommitAsync();
        }

        await Assert.ThrowsAsync<TimeoutException>(async () => await hinted.Task.WaitAsync(WakeUpHints.QuietWindow));
        Assert.NotNull(await temp.Store.GetWorkflowAsync(continuation.Segment.WorkflowId));
    }

    [Fact]
    public async Task AContinueThatThrowsInTheCallersTransaction_LeavesNothingForTheCallerToCommit()
    {
        const string LastWriteOfTheContinue = "backwave_agent_run_continuations";
        await using var temp = TempSqliteStore.Create();
        var runId = await StartRunAsync(temp.Store, budgetKey: "run/tokens");
        var pending = new SignalPost
        {
            RunId = runId, WorkflowId = runId, SignalId = Guid.NewGuid(), WaitKey = "answer", DedupeKey = "pending", Payload = "{}"u8.ToArray(),
        };
        Assert.Equal(SignalPostResult.Posted, await temp.Store.PostSignalAsync(pending, T0));
        await using var connection = new SqliteConnection($"Data Source={temp.Path}");
        await connection.OpenAsync();
        await using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText =
                $"CREATE TRIGGER planted_fault BEFORE INSERT ON {LastWriteOfTheContinue} BEGIN SELECT RAISE(ABORT, 'planted'); END";
            await trigger.ExecuteNonQueryAsync();
        }
        var continuation = Continuation(runId);
        var otherJob = new NewJob(Guid.NewGuid(), "other", "{}"u8.ToArray(), "default", T0);

        await using (var transaction = connection.BeginTransaction())
        {
            await Assert.ThrowsAsync<SqliteException>(async () => await temp.Store.ContinueRunAsync(continuation, T0, transaction));
            Assert.Equal(EnqueueResult.Ok, await temp.Store.EnqueueAsync(otherJob, T0, transaction));
            transaction.Commit();
        }

        var segment = continuation.Segment.WorkflowId;
        Assert.Null(await temp.Store.GetWorkflowAsync(segment));
        Assert.Null(await temp.Store.GetStateBlobAsync(segment, OutputAddress));
        Assert.Empty(await temp.Store.GetRunAttributesAsync(segment));
        Assert.Equal([pending.SignalId], (await temp.Store.ListSignalsAsync(runId)).Select(s => s.SignalId));
        Assert.Equal(runId, Assert.Single(await temp.Store.GetBudgetsAsync(["run/tokens"])).WorkflowId);
        Assert.NotNull(await temp.Store.GetJobAsync(otherJob.JobId));
    }

    private static async Task<Guid> StartRunAsync(SqliteJobStore store, string? budgetKey = null)
    {
        var runId = Guid.NewGuid();
        var workflow = new WorkflowDefinition
        {
            WorkflowId = runId,
            Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)],
        };
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.StartRunAsync(
                workflow, T0, StateAddress, "state"u8.ToArray(), [new(RunAttribute.RunKey, runId.ToString("D"))],
                budgetKey is null ? [] : [new NewBudget { BudgetKey = budgetKey, Mode = BudgetMode.Soft, Unit = "tokens", WorkflowId = runId }]));
        return runId;
    }

    private static RunContinuation Continuation(Guid runId) => new()
    {
        RunId = runId,
        From = runId,
        Segment = new WorkflowDefinition
        {
            WorkflowId = Guid.NewGuid(),
            Members = [new NewJob(Guid.NewGuid(), "segment-root", "{}"u8.ToArray(), SegmentQueue, T0)],
        },
        Attributes = [],
        States = [StateAddress],
        OutputAddress = OutputAddress,
        Output = "output"u8.ToArray(),
    };
}
