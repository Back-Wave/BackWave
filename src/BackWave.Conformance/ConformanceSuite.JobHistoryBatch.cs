using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── Job history batch ───────────────────────────────────────────────────────

    /// <summary>
    /// Gates a job history batch clause on <see cref="ConformanceCapabilities.JobHistoryBatch"/>. Fails the clause
    /// when the declaration and the store disagree, in either direction; otherwise writes the "skipped" line when
    /// the capability is not declared.
    /// </summary>
    private bool ProvidesJobHistoryBatch(
        IJobStore store, [NotNullWhen(true)] out IJobHistoryBatchStore? batch, [CallerMemberName] string clause = "")
    {
        batch = store as IJobHistoryBatchStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.JobHistoryBatch);
        if (declared && batch is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.JobHistoryBatch}, but the store "
                + $"does not implement {nameof(IJobHistoryBatchStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.JobHistoryBatch} from {nameof(Capabilities)}.");
        }
        if (batch is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IJobHistoryBatchStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.JobHistoryBatch}. Add {ConformanceCapabilities.JobHistoryBatch} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.JobHistoryBatch, clause);
    }

    /// <summary>
    /// Certifies that a batch of 30 jobs with different histories (only scheduled, retried one to three times with
    /// failure detail, and succeeded) maps each job to exactly its own <see cref="IJobStore.GetJobHistoryAsync"/>
    /// list, oldest first, and that an id the input repeats is one key whose rows are not doubled.
    /// </summary>
    [Fact]
    public async Task Clause_5_12_JobHistoryBatch_EachJobMapsToItsOwnHistory_OldestFirst_OncePerId()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobHistoryBatch(store, out var batch))
        {
            return;
        }
        var expected = new Dictionary<Guid, List<(JobState, int, string?)>>();
        for (var i = 0; i < 30; i++)
        {
            var queue = $"history-batch-{i}";
            var job = Job(queue: queue);
            await store.EnqueueAsync(job, now: T0);
            var sequence = new List<(JobState, int, string?)> { (JobState.Scheduled, 0, null) };
            expected[job.JobId] = sequence;
            if (i % 3 == 0)
            {
                continue;
            }
            if (i == 29)
            {
                var claimed = Assert.Single(await ClaimAsync(store, T0, queue: queue));
                await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
                sequence.AddRange([(JobState.Leased, 1, null), (JobState.Succeeded, 1, null)]);
                continue;
            }
            var now = T0;
            var retries = 1 + i / 3 % 3;
            for (var attempt = 1; attempt <= retries; attempt++)
            {
                var claimed = Assert.Single(await ClaimAsync(store, now, queue: queue));
                var retryAt = now.AddMinutes(5);
                var detail = $"System.InvalidOperationException: job {i} attempt {attempt}";
                await store.ReportOutcomeAsync(
                    claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Failure(retryAt, "transient"), now, failureDetail: detail);
                sequence.AddRange([(JobState.Leased, attempt, null), (JobState.Scheduled, attempt, detail)]);
                now = retryAt;
            }
        }
        var ids = expected.Keys.ToList();
        Guid[] input = [.. ids.AsEnumerable().Reverse().Take(10), ids[4], .. ids.AsEnumerable().Reverse().Skip(10)];

        var histories = await batch.GetJobHistoriesAsync(input);

        Assert.True(
            histories.Keys.ToHashSet().SetEquals(ids),
            $"The batch returned {histories.Count} keys for {ids.Count} existing jobs; each existing id must be one key.");
        foreach (var (jobId, sequence) in expected)
        {
            var history = histories[jobId];
            Assert.Equal(await store.GetJobHistoryAsync(jobId), history);
            Assert.Equal(sequence, history.Select(t => (t.State, t.Attempt, t.FailureDetail)).ToList());
            Assert.True(
                history.Zip(history.Skip(1)).All(p => p.Second.Ordinal > p.First.Ordinal),
                $"Job {jobId}'s transitions are not in ascending ordinal order.");
        }
    }

    /// <summary>
    /// Certifies that an id of a job that never existed and an id of a purged job are not keys of the result,
    /// while an existing job read in the same batch is.
    /// </summary>
    [Fact]
    public async Task Clause_5_12_JobHistoryBatch_AnUnknownOrPurgedId_IsAbsent()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobHistoryBatch(store, out var batch))
        {
            return;
        }
        var purged = Job();
        await store.EnqueueAsync(purged, now: T0);
        var claimed = Assert.Single(await ClaimAsync(store, T0));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 32));
        var kept = Job();
        await store.EnqueueAsync(kept, now: T0);

        var histories = await batch.GetJobHistoriesAsync([Guid.NewGuid(), purged.JobId, kept.JobId]);

        Assert.Equal([kept.JobId], histories.Keys);
        Assert.Equal(await store.GetJobHistoryAsync(kept.JobId), histories[kept.JobId]);
    }

    /// <summary>
    /// Certifies that on a store that records no history, an existing job that was enqueued and claimed maps to an
    /// empty list, and an unknown id is still not a key.
    /// </summary>
    [Fact]
    public async Task Clause_5_12_JobHistoryBatch_WithHistoryOff_AnExistingJobMapsToAnEmptyList()
    {
        var store = await CreateStoreAsync(JobHistoryPolicy.Off);
        if (!ProvidesJobHistoryBatch(store, out var batch))
        {
            return;
        }
        var job = Job();
        await store.EnqueueAsync(job, now: T0);
        Assert.Single(await ClaimAsync(store, T0));

        var histories = await batch.GetJobHistoriesAsync([job.JobId, Guid.NewGuid()]);

        Assert.Equal([job.JobId], histories.Keys);
        Assert.Empty(histories[job.JobId]);
    }

    /// <summary>
    /// Certifies the page bound: exactly <see cref="StoreBounds.MaxMonitorPageSize"/> ids are read, one more is
    /// rejected whether or not it repeats an id, a null collection is rejected, and an empty one reads as empty.
    /// </summary>
    [Fact]
    public async Task Clause_5_12_JobHistoryBatch_ThePageBound_IsEnforced()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobHistoryBatch(store, out var batch))
        {
            return;
        }
        var job = Job();
        await store.EnqueueAsync(job, now: T0);
        var cap = store.Bounds.MaxMonitorPageSize;
        Guid[] full = [.. Enumerable.Range(0, cap - 1).Select(_ => Guid.NewGuid()), job.JobId];

        var histories = await batch.GetJobHistoriesAsync(full);

        Assert.Equal([job.JobId], histories.Keys);
        await Assert.ThrowsAsync<ArgumentException>(async () => await batch.GetJobHistoriesAsync([.. full, Guid.NewGuid()]));
        await Assert.ThrowsAsync<ArgumentException>(async () => await batch.GetJobHistoriesAsync([.. full, job.JobId]));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await batch.GetJobHistoriesAsync(null!));
        Assert.Empty(await batch.GetJobHistoriesAsync([]));
    }
}
