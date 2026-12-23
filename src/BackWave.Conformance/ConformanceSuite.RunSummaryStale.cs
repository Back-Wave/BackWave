using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private static async Task StartCleanRunAsync(
        IRunIndexStore index, IAgentRunSummaryStore summaries, Guid runId, DateTimeOffset? dueAt, DateTimeOffset writtenAt, Guid? walkFrom = null)
    {
        await StartSummarizedRunAsync(index, StartSummary(runId));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId), 1, dueAt, writtenAt, walkFrom));
    }

    private static async Task<IReadOnlyList<DirtyRunSummary>> ClaimStaleRowsAsync(IAgentRunSummaryStore summaries, DateTimeOffset staleBefore, DateTimeOffset now)
        => await summaries.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = DateTimeOffset.MinValue, StaleBefore = staleBefore }, now);

    /// <summary>
    /// Certifies that a stale mark makes each named clean row with no end time stale at once: a claim returns it after
    /// every dirty row and before every other stale row, at the version it had and with the walk start of its last
    /// write, and a write at that version cleans it and leaves it out of the claims after. It certifies that the mark
    /// leaves a dirty row, a row with an end time, and an id with no row as they are, takes exactly the cap, and
    /// rejects more ids or null while changing nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AStaleMark_PutsACleanLiveRowFirstAmongTheStaleRows_AndLeavesEveryOtherRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (idle, untouched, stale, dirty, ended, idleWalk) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartCleanRunAsync(index, summaries, idle, null, T0, idleWalk);
        await StartCleanRunAsync(index, summaries, untouched, null, T0);
        await StartCleanRunAsync(index, summaries, stale, T0, T0);
        await StartCleanRunAsync(index, summaries, dirty, null, T0);
        await summaries.MarkRunsDirtyAsync([dirty]);
        await StartSummarizedRunAsync(index, StartSummary(ended));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(ended) with { Status = 2, EndedAt = T0 }, 1, null, T0));
        var cap = store.Bounds.MaxMonitorPageSize;

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.MarkRunsStaleAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(
            async () => await summaries.MarkRunsStaleAsync([.. Enumerable.Range(0, cap).Select(_ => Guid.NewGuid()), untouched]));
        await summaries.MarkRunsStaleAsync([]);
        var thrown = await Record.ExceptionAsync(
            async () => await summaries.MarkRunsStaleAsync([.. Enumerable.Range(0, cap - 3).Select(_ => Guid.NewGuid()), idle, dirty, ended]));
        Assert.True(thrown is null, $"A stale mark of exactly the cap threw {thrown?.GetType().Name}: {thrown?.Message}");

        Assert.Equal(
            [new DirtyRunSummary(dirty, "triage", 2, WalkFrom: null), new DirtyRunSummary(idle, "triage", 1, idleWalk), new DirtyRunSummary(stale, "triage", 1, WalkFrom: null)],
            await summaries.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = T0.AddMinutes(1), StaleBefore = T0.AddMinutes(1) }, T0.AddMinutes(2)));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(idle) with { Status = 1 }, 1, null, T0.AddMinutes(3)));
        Assert.DoesNotContain(
            idle, (await ClaimStaleRowsAsync(summaries, DateTimeOffset.MaxValue, T0.AddHours(1))).Select(row => row.RunId));
    }

    /// <summary>
    /// Certifies that a live clean row whose last write gave no due time is never stale: a claim with
    /// <see cref="DirtyRunSummaryQuery.StaleBefore"/> = <see cref="DateTimeOffset.MaxValue"/> leaves it out, also when an
    /// earlier write gave the row a due time, and takes a row whose write gave one. A mark still makes the row dirty,
    /// so a claim takes it in the dirty group, and a write with no due time at the version that claim returned
    /// cleans it, after which no claim takes it again.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARowWrittenWithNoDueTime_IsNeverStale_AndAMarkStillMakesItDirty()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (waiting, rewritten, due) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartCleanRunAsync(index, summaries, waiting, dueAt: null, T0.AddSeconds(1));
        await StartCleanRunAsync(index, summaries, rewritten, DueBeforeEveryWrite, T0.AddSeconds(1));
        await StartCleanRunAsync(index, summaries, due, DueBeforeEveryWrite, T0.AddSeconds(1));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(rewritten) with { Status = 2 }, 1, dueAt: null, T0.AddSeconds(2)));
        Task<IReadOnlyList<DirtyRunSummary>> ClaimEveryRowAsync(DateTimeOffset now)
            => summaries.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MaxValue }, now).AsTask();

        Assert.Equal([new DirtyRunSummary(due, "triage", 1, WalkFrom: null)], await ClaimEveryRowAsync(T0.AddDays(1)));

        await summaries.MarkRunsDirtyAsync([waiting]);
        Assert.Equal([new DirtyRunSummary(waiting, "triage", 2, WalkFrom: null), new DirtyRunSummary(due, "triage", 1, WalkFrom: null)], await ClaimEveryRowAsync(T0.AddDays(2)));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(waiting) with { Status = 1 }, 2, dueAt: null, T0.AddDays(3)));
        Assert.Equal([new DirtyRunSummary(due, "triage", 1, WalkFrom: null)], await ClaimEveryRowAsync(T0.AddDays(4)));
    }

    /// <summary>
    /// Certifies that a clean row goes stale from the later of its last write's due time and that write's time: a row
    /// due after its write is left out by a claim whose <see cref="DirtyRunSummaryQuery.StaleBefore"/> is the due time
    /// and taken by one a tick after it, and a row due before its write is left out at the write time and taken a
    /// tick after it. A write the store refuses leaves the instant as it was.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARowGoesStale_FromTheLaterOfItsDueTimeAndItsWrite()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (dueLater, dueEarlier) = (Guid.NewGuid(), Guid.NewGuid());
        var writtenAt = T0.AddMinutes(1);
        var dueAt = writtenAt.AddMinutes(10);
        await StartCleanRunAsync(index, summaries, dueLater, dueAt, writtenAt);
        await StartCleanRunAsync(index, summaries, dueEarlier, writtenAt.AddMinutes(-10), writtenAt);
        Assert.False(await WriteOneSummaryAsync(summaries, StartSummary(dueLater) with { Status = 1 }, 2, DueBeforeEveryWrite, writtenAt.AddSeconds(1)));
        var afterEveryInstant = T0.AddHours(1);

        Assert.Empty(await ClaimStaleRowsAsync(summaries, writtenAt, afterEveryInstant));
        Assert.Equal([new DirtyRunSummary(dueEarlier, "triage", 1, WalkFrom: null)], await ClaimStaleRowsAsync(summaries, writtenAt.AddTicks(1), afterEveryInstant));
        Assert.Empty(await ClaimStaleRowsAsync(summaries, dueAt, afterEveryInstant));
        Assert.Equal([new DirtyRunSummary(dueLater, "triage", 1, WalkFrom: null)], await ClaimStaleRowsAsync(summaries, dueAt.AddTicks(1), afterEveryInstant));
    }

    /// <summary>
    /// Certifies that a claim takes the stale rows earliest stale instant first, not oldest refresh first: of four
    /// rows written one after another, with due times that put their stale instants in another order, a claim with a
    /// limit of three takes a dirty row and then the two rows whose instants come first, and the next claim takes the
    /// other two in the order of their instants. The dirty row comes first although it was refreshed after every one
    /// of those instants.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_TakesStaleRowsEarliestStaleInstantFirst()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (first, second, third, fourth, dirty) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartCleanRunAsync(index, summaries, fourth, T0.AddSeconds(40), T0.AddSeconds(1));
        await StartCleanRunAsync(index, summaries, third, T0.AddSeconds(30), T0.AddSeconds(2));
        await StartCleanRunAsync(index, summaries, first, DueBeforeEveryWrite, T0.AddSeconds(3));
        await StartCleanRunAsync(index, summaries, second, T0.AddSeconds(20), T0.AddSeconds(4));
        await StartSummarizedRunAsync(index, StartSummary(dirty), now: T0.AddMinutes(1));
        async Task<IEnumerable<Guid>> ClaimAsync(int limit)
            => (await summaries.ClaimDirtyRunSummariesAsync(
                new() { RefreshedBefore = T0.AddMinutes(2), StaleBefore = T0.AddMinutes(2), Limit = limit }, T0.AddHours(1))).Select(row => row.RunId);

        Assert.Equal([dirty, first, second], await ClaimAsync(3));
        Assert.Equal([third, fourth], await ClaimAsync(100));
    }

    /// <summary>
    /// Certifies that a claim of a stale row restarts the row's stale window at the claim instant: a later claim whose
    /// <see cref="DirtyRunSummaryQuery.StaleBefore"/> is before or at that instant leaves the row out, one a tick after
    /// it takes the row again at its clean version, and a write at that version is accepted.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaimOfAStaleRow_RestartsItsStaleWindow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        await StartCleanRunAsync(index, summaries, runId, DueBeforeEveryWrite, T0);
        var claimedAt = T0.AddMinutes(10);

        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(5), claimedAt));
        Assert.Empty(await ClaimStaleRowsAsync(summaries, T0.AddMinutes(5), claimedAt.AddMinutes(1)));
        Assert.Empty(await ClaimStaleRowsAsync(summaries, claimedAt, claimedAt.AddMinutes(1)));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)], await ClaimStaleRowsAsync(summaries, claimedAt.AddTicks(1), claimedAt.AddMinutes(2)));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 1 }, 1, DueBeforeEveryWrite, claimedAt.AddMinutes(3)));
    }
}
