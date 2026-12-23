using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// Pins the Wake-Up Hint on Reschedule: a Scheduled job moved to now signals the same DBMS_ALERT as a due
/// enqueue, on its own commit or the caller's. A move later, or earlier but still in the future, or of an
/// AwaitingParent child, signals nothing. Every job is enqueued in the future, so setup never signals,
/// and each test uses its own queue, so a signal from anything else on the alert cannot pass for this
/// one. These are integration tests: they need "docker compose up -d oracle".
/// </summary>
[Collection("oracle")]
public sealed class OracleRescheduleWakeUpHintTests
{
    private static NewJob Job(string queue, DateTimeOffset dueTime, IReadOnlyList<Guid>? parents = null) =>
        new(Guid.NewGuid(), "reschedule-probe", "{}"u8.ToArray(), queue, dueTime)
        {
            Parents = parents ?? [],
        };

    private static string UniqueQueue() => $"resched-{Guid.NewGuid():N}";

    [Fact]
    public async Task Reschedule_ScheduledJobToNow_SignalsAWakeHint()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var job = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now));

        await using var sink = await OracleHintSink.StartAsync(store);

        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(job.JobId, now, "alice", now));

        // DBMS_ALERT merges signals that arrive before the waiter reads, so this cannot tell one signal
        // from two sent together. The quiet window only catches a repeat that arrives after the first.
        await sink.WaitForAsync(queue);
        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Equal([queue], sink.For(queue));
    }

    [Fact]
    public async Task Reschedule_ScheduledJobLater_SignalsNoWakeHint()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var job = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now));

        await using var sink = await OracleHintSink.StartAsync(store);

        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(job.JobId, now.AddHours(2), "alice", now));

        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Empty(sink.For(queue));
    }

    [Fact]
    public async Task Reschedule_ScheduledJobEarlierButStillInTheFuture_SignalsNoWakeHint()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var job = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now));

        await using var sink = await OracleHintSink.StartAsync(store);

        // Earlier is not due: a pump woken now would find nothing to claim.
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(job.JobId, now.AddMinutes(30), "alice", now));

        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Empty(sink.For(queue));
    }

    [Fact]
    public async Task Reschedule_AwaitingParentChildToNow_SignalsNoWakeHint()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var parent = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(parent, now));
        var child = Job(queue, dueTime: now.AddHours(1), parents: [parent.JobId]);
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(child, now));
        Assert.Equal(JobState.AwaitingParent, (await store.GetJobAsync(child.JobId))!.State);

        await using var sink = await OracleHintSink.StartAsync(store);

        // The child cannot run until its parent resolves, so waking a pump for it would be pointless.
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(child.JobId, now, "alice", now));

        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Empty(sink.For(queue));
    }

    [Fact]
    public async Task Reschedule_InACallerTransactionThatRollsBack_SignalsNoWakeHint()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var job = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now));
        var dueBefore = (await store.GetJobAsync(job.JobId))!.DueTime;

        await using var sink = await OracleHintSink.StartAsync(store);

        await using (var caller = new OracleConnection(OracleTestDatabase.ConnectionString))
        {
            await caller.OpenAsync();
            await using var transaction = caller.BeginTransaction();
            Assert.Equal(RescheduleResult.Rescheduled,
                await store.RescheduleAsync(job.JobId, now, "alice", now, transaction));
            await transaction.RollbackAsync();
        }

        await Task.Delay(OracleHintSink.QuietWindow);
        Assert.Empty(sink.For(queue));
        Assert.Equal(dueBefore, (await store.GetJobAsync(job.JobId))!.DueTime);
    }

    [Fact]
    public async Task Reschedule_InACallerTransaction_SignalsTheWakeHintOnlyOnCommit()
    {
        var store = await OracleTestDatabase.CreateFreshHintedStoreAsync();
        var now = DateTimeOffset.UtcNow;
        var queue = UniqueQueue();
        var job = Job(queue, dueTime: now.AddHours(1));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now));

        await using var sink = await OracleHintSink.StartAsync(store);

        await using (var caller = new OracleConnection(OracleTestDatabase.ConnectionString))
        {
            await caller.OpenAsync();
            await using var transaction = caller.BeginTransaction();
            Assert.Equal(RescheduleResult.Rescheduled,
                await store.RescheduleAsync(job.JobId, now, "alice", now, transaction));

            // The caller has not committed, so a pump woken now would find the old due time.
            await Task.Delay(OracleHintSink.QuietWindow);
            Assert.Empty(sink.For(queue));

            await transaction.CommitAsync();
        }

        await sink.WaitForAsync(queue);
        Assert.Equal([queue], sink.For(queue));
    }
}
