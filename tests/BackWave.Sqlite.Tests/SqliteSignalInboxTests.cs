using System.Collections.Concurrent;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteSignalInboxTests
{
    private const string WaitKey = "approve";
    private const string SuccessorQueue = "inbox";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task APostThatWakesAWaitingSuccessor_PublishesItsQueueOnce_AfterItsOwnCommit()
    {
        await using var temp = TempSqliteStore.Create();
        var (workflowId, successorId) = await WaitingSuccessorAsync(temp.Store);
        var hints = new ConcurrentQueue<string>();
        await using var subscription = await temp.Store.SubscribeAsync(hints.Enqueue);

        Assert.Equal(SignalPostResult.Posted, await temp.Store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1)));

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (hints.IsEmpty && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        await Task.Delay(WakeUpHints.QuietWindow);
        Assert.Equal([SuccessorQueue], hints.ToArray());
        Assert.Equal(T0.AddMinutes(1), (await temp.Store.GetJobAsync(successorId))!.DueTime);
    }

    [Fact]
    public async Task APostInACallerTransaction_PublishesNothing_EvenAfterTheCommit()
    {
        await using var temp = TempSqliteStore.Create();
        var (workflowId, successorId) = await WaitingSuccessorAsync(temp.Store);
        var hinted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = await temp.Store.SubscribeAsync(queue => hinted.TrySetResult(queue));

        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        await caller.OpenAsync();
        await using (var transaction = caller.BeginTransaction())
        {
            Assert.Equal(SignalPostResult.Posted, await temp.Store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1), transaction));
            await transaction.CommitAsync();
        }

        await Assert.ThrowsAsync<TimeoutException>(async () => await hinted.Task.WaitAsync(WakeUpHints.QuietWindow));
        Assert.Equal(T0.AddMinutes(1), (await temp.Store.GetJobAsync(successorId))!.DueTime);
    }

    [Fact]
    public async Task ARunWithMoreThanAThousandPendingSignals_CountsThemAllTowardTheCap_AndClaimsThemInSequenceOrder()
    {
        const int Cap = 1_100;
        await using var temp = TempSqliteStore.Create(bounds: StoreBounds.Default with { MaxPendingSignalsPerRun = Cap });
        var runId = Guid.NewGuid();
        var (first, slots) = await LeasedWorkflowAsync(temp.Store, members: 3);
        var (second, _) = await LeasedWorkflowAsync(temp.Store, members: 1);
        var posts = Enumerable.Range(0, Cap).Select(i => Signal(i % 2 == 0 ? second : first, $"s{i}", runId)).ToList();
        foreach (var post in posts)
        {
            Assert.Equal(SignalPostResult.Posted, await temp.Store.PostSignalAsync(post, T0));
        }

        Assert.Equal(SignalPostResult.InboxFull, await temp.Store.PostSignalAsync(Signal(first, "one-too-many", runId), T0));

        var claimed = new List<Guid>();
        foreach (var slot in slots)
        {
            claimed.Add(Assert.IsType<WaitDecision.Claimed>(await temp.Store.DecideAsync(WaitFor(first, slot), T0)).Signal.SignalId);
        }
        Assert.Equal(posts.Where(p => p.WorkflowId == first).Take(slots.Count).Select(p => p.SignalId), claimed);
        foreach (var room in Enumerable.Range(0, slots.Count))
        {
            Assert.Equal(SignalPostResult.Posted, await temp.Store.PostSignalAsync(Signal(second, $"room-{room}", runId), T0));
        }
        Assert.Equal(SignalPostResult.InboxFull, await temp.Store.PostSignalAsync(Signal(second, "full-again", runId), T0));
    }

    private static async Task<(Guid WorkflowId, Guid SuccessorId)> WaitingSuccessorAsync(SqliteJobStore store)
    {
        var (workflowId, slots) = await LeasedWorkflowAsync(store, members: 1);
        var slot = (await store.GetJobAsync(slots[0]))!;
        var request = WaitFor(workflowId, slot.JobId);
        Assert.IsType<WaitDecision.Held>(await store.DecideAsync(request, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(request.Successor.JobId))!.State);
        return (workflowId, request.Successor.JobId);
    }

    private static async Task<(Guid WorkflowId, IReadOnlyList<Guid> Slots)> LeasedWorkflowAsync(SqliteJobStore store, int members)
    {
        var workflowId = Guid.NewGuid();
        var queue = $"slots-{Guid.NewGuid():N}";
        var jobs = Enumerable.Range(0, members).Select(_ => new NewJob(Guid.NewGuid(), "inbox-slot", default, queue, T0)).ToList();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = jobs }, T0));
        Assert.Equal(members, (await store.ClaimAsync(new ClaimRequest("w1", [queue], members, TimeSpan.FromMinutes(5), T0))).Count);
        return (workflowId, [.. jobs.Select(job => job.JobId)]);
    }

    private static WaitRequest WaitFor(Guid workflowId, Guid slotId) => new()
    {
        WorkflowId = workflowId,
        SlotId = slotId,
        WaitKey = WaitKey,
        Successor = new NewJob(Guid.NewGuid(), "inbox-probe", default, SuccessorQueue, T0.AddDays(1)) { Parents = [slotId] },
    };

    private static SignalPost Signal(Guid workflowId, string dedupeKey, Guid? runId = null) => new()
    {
        RunId = runId ?? workflowId,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = WaitKey,
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };
}
