using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private bool ProvidesJobOutputBatch(
        IJobStore store, [NotNullWhen(true)] out IJobOutputBatchStore? batch, [CallerMemberName] string clause = "")
    {
        batch = store as IJobOutputBatchStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.JobOutputBatch);
        if (declared && batch is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.JobOutputBatch}, but the store "
                + $"does not implement {nameof(IJobOutputBatchStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.JobOutputBatch} from {nameof(Capabilities)}.");
        }
        if (batch is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IJobOutputBatchStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.JobOutputBatch}. Add {ConformanceCapabilities.JobOutputBatch} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.JobOutputBatch, clause);
    }

    /// <summary>
    /// Certifies that a batch over jobs in every output case (succeeded with outputs of different sizes up to
    /// <see cref="StoreBounds.MaxOutputBytes"/>, succeeded with an empty output, succeeded with none, dead-lettered or
    /// cancelled with an output reported, leased, scheduled, and unknown) holds, for each id, exactly what
    /// <see cref="IJobStore.GetJobOutputAsync"/> returns for it, and that an id the input repeats is one key.
    /// </summary>
    [Fact]
    public async Task Clause_Output_Batch_EachJobMapsToWhatGetJobOutputReturns_OncePerId()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobOutputBatch(store, out var batch))
        {
            return;
        }
        var written = new Dictionary<Guid, byte[]>();
        var ids = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            var output = Output(1 + i * 7);
            written[await EndAsync(new JobOutcome.Success(), output)] = output;
        }
        var atCap = Output(store.Bounds.MaxOutputBytes);
        written[await EndAsync(new JobOutcome.Success(), atCap)] = atCap;
        await EndAsync(new JobOutcome.Success(), Array.Empty<byte>());
        await EndAsync(new JobOutcome.Success(), null);
        await EndAsync(new JobOutcome.Failure(null, "fatal"), Output());
        await EndAsync(new JobOutcome.Cancelled("worker-abort"), Output());
        var leased = Job(queue: "output-batch-leased");
        await store.EnqueueAsync(leased, now: T0);
        Assert.Single(await ClaimAsync(store, T0, queue: leased.Queue));
        var scheduled = Job(queue: "output-batch-scheduled");
        await store.EnqueueAsync(scheduled, now: T0);
        ids.AddRange([leased.JobId, scheduled.JobId, Guid.NewGuid()]);
        Guid[] input = [.. ids.AsEnumerable().Reverse().Take(8), ids[2], ids[^1], .. ids.AsEnumerable().Reverse().Skip(8)];

        var outputs = await batch.GetJobOutputsAsync(input);

        foreach (var (jobId, output) in written)
        {
            Assert.True(outputs.ContainsKey(jobId), $"Job {jobId} succeeded with output, but the batch has no key for it.");
            Assert.Equal(output, outputs[jobId].ToArray());
        }
        Assert.True(outputs.Keys.All(ids.Contains), "The batch returned a key that is not one of the ids it was asked for.");
        foreach (var jobId in ids)
        {
            if (await store.GetJobOutputAsync(jobId) is { } single)
            {
                Assert.True(outputs.ContainsKey(jobId), $"GetJobOutputAsync reads an output for job {jobId}, but the batch has no key for it.");
                Assert.Equal(single.ToArray(), outputs[jobId].ToArray());
            }
            else
            {
                Assert.False(outputs.ContainsKey(jobId), $"GetJobOutputAsync reads no output for job {jobId}, but the batch has a key for it.");
            }
        }

        async Task<Guid> EndAsync(JobOutcome outcome, ReadOnlyMemory<byte>? output)
        {
            var job = Job(queue: $"output-batch-{ids.Count}");
            ids.Add(job.JobId);
            await store.EnqueueAsync(job, now: T0);
            var claimed = Assert.Single(await ClaimAsync(store, T0, queue: job.Queue));
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(
                claimed.JobId, "w1", claimed.Attempt, outcome, T0, output: output));
            return job.JobId;
        }
    }

    /// <summary>
    /// Certifies that an id of a job that never existed and an id of a purged job that had output are not keys of
    /// the result, while an existing job with output read in the same batch is.
    /// </summary>
    [Fact]
    public async Task Clause_Output_Batch_AnUnknownOrPurgedId_IsAbsent()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobOutputBatch(store, out var batch))
        {
            return;
        }
        var purged = Job(queue: "output-batch-purged");
        await store.EnqueueAsync(purged, now: T0);
        var claimed = Assert.Single(await ClaimAsync(store, T0, queue: purged.Queue));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0, output: Output());
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 32));
        var kept = Job(queue: "output-batch-kept");
        await store.EnqueueAsync(kept, now: T0.AddHours(1));
        claimed = Assert.Single(await ClaimAsync(store, T0.AddHours(1), queue: kept.Queue));
        var output = Output(24);
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0.AddHours(1), output: output);

        var outputs = await batch.GetJobOutputsAsync([Guid.NewGuid(), purged.JobId, kept.JobId]);

        Assert.Equal([kept.JobId], outputs.Keys);
        Assert.Equal(output, outputs[kept.JobId].ToArray());
    }

    /// <summary>
    /// Certifies the page bound: exactly <see cref="StoreBounds.MaxMonitorPageSize"/> ids are read, one more is
    /// rejected whether or not it repeats an id, a null collection is rejected, and an empty one reads as empty.
    /// </summary>
    [Fact]
    public async Task Clause_Output_Batch_ThePageBound_IsEnforced()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesJobOutputBatch(store, out var batch))
        {
            return;
        }
        var job = Job();
        await store.EnqueueAsync(job, now: T0);
        var claimed = Assert.Single(await ClaimAsync(store, T0));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0, output: Output());
        var cap = store.Bounds.MaxMonitorPageSize;
        Guid[] full = [.. Enumerable.Range(0, cap - 1).Select(_ => Guid.NewGuid()), job.JobId];

        var outputs = await batch.GetJobOutputsAsync(full);

        Assert.Equal([job.JobId], outputs.Keys);
        await Assert.ThrowsAsync<ArgumentException>(async () => await batch.GetJobOutputsAsync([.. full, Guid.NewGuid()]));
        await Assert.ThrowsAsync<ArgumentException>(async () => await batch.GetJobOutputsAsync([.. full, job.JobId]));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await batch.GetJobOutputsAsync(null!));
        Assert.Empty(await batch.GetJobOutputsAsync([]));
    }
}
