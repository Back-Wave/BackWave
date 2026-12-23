using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private static readonly DateTimeOffset AfterEveryEnd = T0.AddYears(1);

    /// <summary>A run that a node of an earlier version started: its workflow and its <c>$run</c> row, and no summary row.</summary>
    private static async Task StartUnsummarizedRunAsync(IRunIndexStore index, Guid runId, DateTimeOffset? now = null, Guid? workflowId = null, string? name = "triage")
        => Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(workflowId ?? runId, [WorkflowMember(dueTime: T0.AddDays(1))], name: name), now ?? T0, BlobAddress(80), BlobContent(4), [RunRow(runId)]));

    /// <summary>A summary row that no workflow indexes under <c>$run</c>, as a retention sweep that kept no summaries leaves it.</summary>
    private static async Task StartOrphanedRowAsync(IRunIndexStore index, Guid runId)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(80), BlobContent(4), [new("tenant", "acme")],
            summary: StartSummary(runId)));

    /// <summary>
    /// Certifies that a reconcile deletes the row of a run that no workflow indexes under <c>$run</c>, keeps the row of
    /// a run that a workflow indexes, also when only a later segment does, and that a second reconcile changes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcile_DeletesTheRowOfARunNoWorkflowIndexes()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (orphan, live, laterSegmentOnly) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartOrphanedRowAsync(index, orphan);
        await StartSummarizedRunAsync(index, StartSummary(live));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(laterSegmentOnly, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(80), BlobContent(4), [],
            summary: StartSummary(laterSegmentOnly)));
        await StartUnsummarizedRunAsync(index, laterSegmentOnly, workflowId: Guid.NewGuid());

        Assert.Equal(new RunSummaryReconcileResult(1, 0, 0), await summaries.ReconcileRunSummariesAsync(10, AfterEveryEnd));

        Assert.True(
            new HashSet<Guid> { live, laterSegmentOnly }.SetEquals(await RunIdsAsync(store, summaries)),
            "The reconcile did not delete exactly the row of the run that no workflow indexes.");
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(10, AfterEveryEnd));
    }

    /// <summary>
    /// Certifies that a reconcile adds a row for a run that a workflow indexes under <c>$run</c> and that has none:
    /// dirty at dirty version 1, with the refresh time <see cref="DateTimeOffset.MinValue"/>, so a claim takes it
    /// first and the agents filter finds it; with the name, the id, and the creation time of the run's newest
    /// workflow with a name that is not empty as its agent, segment, and start time, and no other value; and that a
    /// refresh at version 1 stores its values and refresh time and cleans it. A run whose workflows have no name gets
    /// no row, and a second reconcile changes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcile_AddsADirtyRowForAnIndexedRunWithNone()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, segment, unnamed, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // A fraction of a second down to the microsecond, the finest a creation time keeps on every store.
        var startedAt = T0.AddMinutes(1).AddTicks(1_234_560);
        await StartUnsummarizedRunAsync(index, runId);
        await StartUnsummarizedRunAsync(index, runId, now: startedAt, workflowId: segment);
        await StartUnsummarizedRunAsync(index, runId, now: T0.AddMinutes(2), workflowId: Guid.NewGuid(), name: "");
        await StartUnsummarizedRunAsync(index, runId, now: T0.AddMinutes(3), workflowId: Guid.NewGuid(), name: null);
        await StartUnsummarizedRunAsync(index, unnamed, name: null);
        await StartSummarizedRunAsync(index, StartSummary(other));

        Assert.Equal(new RunSummaryReconcileResult(0, 1, 0), await summaries.ReconcileRunSummariesAsync(10, AfterEveryEnd));

        var row = Assert.Single(await AllRunSummariesAsync(store, summaries), row => row.Summary.RunId == runId);
        var placeholder = new RunSummaryValues { RunId = runId, Segment = segment, Agent = "triage", Version = 0, Status = 0, StartedAt = startedAt };
        Assert.Equal((placeholder, DateTimeOffset.MinValue), (row.Summary, row.RefreshedAt));
        Assert.True(
            new HashSet<Guid> { runId, other }.SetEquals(await RunIdsAsync(store, summaries)),
            "The reconcile added a row for a run whose workflows have no name.");
        Assert.Equal(
            [new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)],
            await summaries.ClaimDirtyRunSummariesAsync(new() { Agents = ["triage"], RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = T0, Limit = 1 }, T0.AddMinutes(4)));
        Assert.Equal(
            [new DirtyRunSummary(other, "triage", 1, WalkFrom: null), new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)],
            await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(4)));

        var refreshed = StartSummary(runId) with { Segment = segment, Status = 1 };
        Assert.True(await WriteOneSummaryAsync(summaries, refreshed, 1, DueBeforeEveryWrite, T0.AddMinutes(4).AddSeconds(30)));
        var written = Assert.Single(await AllRunSummariesAsync(store, summaries), row => row.Summary.RunId == runId);
        Assert.Equal((refreshed, T0.AddMinutes(4).AddSeconds(30)), (written.Summary, written.RefreshedAt));
        Assert.Equal([other], (await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(5))).Select(dirty => dirty.RunId));
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(10, AfterEveryEnd));
    }

    /// <summary>
    /// Certifies that a reconcile leaves every row of an indexed run as it is: a clean row with refreshed values, a
    /// dirty row, and the row of a run whose first segment the retention sweep deleted while a later one remains keep
    /// their values, versions, and refresh times.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcile_LeavesTheRowOfAnIndexedRunAsItIs()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (clean, dirty, continued, segment) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(clean));
        Assert.True(await WriteOneSummaryAsync(
            summaries, StartSummary(clean) with { Status = 2, NodeExecutions = 4 }, 1, DueBeforeEveryWrite, T0.AddMinutes(1), Guid.NewGuid()));
        await StartSummarizedRunAsync(index, StartSummary(dirty), now: T0.AddSeconds(1));
        await summaries.MarkRunsDirtyAsync([dirty]);
        var queue = $"reconcile-{continued:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(continued, [WorkflowMember(queue: queue)], name: "triage"), T0, BlobAddress(80), BlobContent(4), [RunRow(continued)],
            summary: StartSummary(continued)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(segment, [WorkflowMember(queue: queue, dueTime: T0.AddMinutes(1))], name: "triage"), T0, BlobAddress(80), BlobContent(4),
            [RunRow(continued)]));
        var claimed = Assert.Single(await ClaimAsync(store, T0, queue: queue));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));
        DirtyRunSummaryQuery everyLiveRow = new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MaxValue, Limit = store.Bounds.MaxMonitorPageSize };
        var versions = (await summaries.ClaimDirtyRunSummariesAsync(everyLiveRow, T0.AddHours(2))).OrderBy(row => row.RunId).ToList();
        var rows = await AllRunSummariesAsync(store, summaries);

        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(10, AfterEveryEnd));

        Assert.Equal(rows, await AllRunSummariesAsync(store, summaries));
        Assert.Equal(versions, (await summaries.ClaimDirtyRunSummariesAsync(everyLiveRow, T0.AddHours(2))).OrderBy(row => row.RunId));
        Assert.Equal(3, rows.Count);
    }

    /// <summary>
    /// Certifies that the limit bounds each half of a reconcile on its own: with three rows to delete and three rows to
    /// add, a limit of 2 deletes two and adds two, the next call deletes and adds the last one each, and the call after
    /// that changes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcile_DeletesAtMostTheLimit_AndAddsAtMostTheLimit()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        Guid[] unsummarized = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        foreach (var runId in unsummarized)
        {
            await StartOrphanedRowAsync(index, Guid.NewGuid());
            await StartUnsummarizedRunAsync(index, runId);
        }

        Assert.Equal(new RunSummaryReconcileResult(2, 2, 0), await summaries.ReconcileRunSummariesAsync(2, AfterEveryEnd));
        Assert.Equal(new RunSummaryReconcileResult(1, 1, 0), await summaries.ReconcileRunSummariesAsync(2, AfterEveryEnd));
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(2, AfterEveryEnd));

        Assert.True(unsummarized.ToHashSet().SetEquals(await RunIdsAsync(store, summaries)), "The reconciles did not end with one row per indexed run.");
    }

    /// <summary>
    /// Certifies that a reconcile marks, as a mark does, each clean row with no end time whose segment has a member that
    /// ended after the row's refresh time and before the given cutoff, also when that segment is a later workflow of the
    /// run than its first, and only such a row: not a row refreshed after
    /// its member ended, not a row whose member ended at the cutoff, not a row with an end time, and not a row that is
    /// already dirty; that it marks at most the limit; and that once a refresh writes a marked row, a reconcile leaves
    /// it as it is.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcile_MarksALiveRowWhoseSegmentChangedAfterItsRefresh()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (changed, alsoChanged, readAfter, ended, dirty, endsAtTheCutoff)
            = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var cutoff = T0.AddSeconds(90);
        var walks = new Dictionary<Guid, Guid>();
        foreach (var runId in new[] { changed, alsoChanged, readAfter, ended, dirty, endsAtTheCutoff })
        {
            walks[runId] = Guid.NewGuid();
            var queue = $"reconcile-{runId:N}";
            var segment = runId == alsoChanged ? Guid.NewGuid() : runId;
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(runId, [WorkflowMember(queue: segment == runId ? queue : $"{queue}-first")], name: "triage"), T0, BlobAddress(80),
                BlobContent(4), [RunRow(runId)], summary: StartSummary(runId)));
            if (segment != runId)
            {
                Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                    Workflow(segment, [WorkflowMember(queue: queue)], name: "triage"), T0, BlobAddress(80), BlobContent(4), [RunRow(runId)]));
            }
            Assert.True(await WriteOneSummaryAsync(
                summaries, StartSummary(runId) with { Segment = segment, EndedAt = runId == ended ? T0.AddSeconds(30) : null }, 1, null,
                T0.AddSeconds(30), walks[runId]));
            var endsAt = runId == endsAtTheCutoff ? cutoff : T0.AddMinutes(1);
            var claimed = Assert.Single(await ClaimAsync(store, endsAt, queue: queue));
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), endsAt);
        }
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(readAfter) with { Status = 2 }, 1, null, T0.AddMinutes(2)));
        await summaries.MarkRunsDirtyAsync([dirty]);

        Assert.Equal(new RunSummaryReconcileResult(0, 0, 1), await summaries.ReconcileRunSummariesAsync(1, cutoff));
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 1), await summaries.ReconcileRunSummariesAsync(1, cutoff));
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(1, cutoff));

        Assert.Equal(
            new[] { changed, alsoChanged, dirty }.Select(runId => new DirtyRunSummary(runId, "triage", 2, walks[runId])).OrderBy(row => row.RunId),
            (await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(3))).OrderBy(row => row.RunId));
        foreach (var runId in new[] { changed, alsoChanged, dirty })
        {
            Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 2 }, 2, null, T0.AddMinutes(4)));
        }
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 0), await summaries.ReconcileRunSummariesAsync(10, cutoff));
        Assert.Equal(new RunSummaryReconcileResult(0, 0, 1), await summaries.ReconcileRunSummariesAsync(10, cutoff.AddSeconds(1)));
        Assert.Equal(
            new DirtyRunSummary(endsAtTheCutoff, "triage", 2, walks[endsAtTheCutoff]), Assert.Single(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(5))));
    }

    /// <summary>
    /// Certifies that a reconcile limit below 1 is rejected with an <see cref="ArgumentOutOfRangeException"/> and
    /// changes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AReconcileLimitBelowOne_IsRejected()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (orphan, unsummarized) = (Guid.NewGuid(), Guid.NewGuid());
        await StartOrphanedRowAsync(index, orphan);
        await StartUnsummarizedRunAsync(index, unsummarized);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ReconcileRunSummariesAsync(0, AfterEveryEnd));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ReconcileRunSummariesAsync(-1, AfterEveryEnd));

        Assert.Equal([orphan], await RunIdsAsync(store, summaries));
        Assert.Equal(new RunSummaryReconcileResult(1, 1, 0), await summaries.ReconcileRunSummariesAsync(1, AfterEveryEnd));
    }

    /// <summary>
    /// Certifies that reconciles on several hosts at once each succeed, and that together they delete each row of a
    /// run that is gone once and add one row for each run that has none, each counted by the call that changed it.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ConcurrentReconciles_EachChangeARowOnce_AndNoneFails()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        const int runs = 40, callers = 8;
        var unsummarized = Enumerable.Range(0, runs).Select(_ => Guid.NewGuid()).ToHashSet();
        foreach (var runId in unsummarized)
        {
            await StartOrphanedRowAsync(index, Guid.NewGuid());
            await StartUnsummarizedRunAsync(index, runId);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
        {
            try
            {
                return await summaries.ReconcileRunSummariesAsync(runs, AfterEveryEnd);
            }
            catch (Exception exception)
            {
                Assert.Fail($"A reconcile that ran beside {callers - 1} others threw {exception.GetType().Name}: {exception.Message}");
                throw;
            }
        })));

        Assert.Equal((runs, runs), (results.Sum(result => result.Deleted), results.Sum(result => result.Added)));
        Assert.True(unsummarized.SetEquals(await RunIdsAsync(store, summaries)), "The reconciles did not end with one row per indexed run.");
        Assert.All(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)), dirty => Assert.Equal(1, dirty.Version));
    }
}
