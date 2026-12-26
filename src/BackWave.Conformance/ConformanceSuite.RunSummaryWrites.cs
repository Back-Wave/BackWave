using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private static RunSummaryValues BatchValues(Guid runId, int position, DateTimeOffset? endedAt) => new()
    {
        RunId = runId,
        Segment = Guid.NewGuid(),
        Agent = $"triage-{position}",
        Version = 10 + position,
        Principal = $"principal-{position}",
        Subject = $"subject-{position}",
        ParentRunId = Guid.NewGuid(),
        Status = 10 + position,
        WaitReason = 10 + position,
        WaitingSince = T0.AddSeconds(10 + position),
        Attention = position == 0,
        FailureReason = $"failure-{position}",
        NodeExecutions = 10 + position,
        StartedAt = T0.AddSeconds(-10 - position),
        EndedAt = endedAt,
        BudgetHold = new()
        {
            Effect = $"effect-{position}", ScopeKey = $"key-{position}", ScopeValue = $"value-{position}", Unit = $"unit-{position}",
            Bound = 10 + position, Since = T0.AddSeconds(10 + position),
        },
    };

    /// <summary>
    /// Certifies that a claim returns the walk start of the row's last accepted write: a stale claim returns it, a dirty
    /// claim after a mark returns it, and so does each later claim. A write the store refuses leaves the walk start as
    /// it was, both a write at a version before a later mark and a write above the row's dirty version, and a write for
    /// a run with no row creates none. An accepted write with another walk start replaces it, both a write that cleans
    /// a dirty row and a write at the clean version after a stale claim. A later accepted write with no walk start
    /// clears it, so the next claim returns null.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_ReturnsTheWalkStartOfTheLastAcceptedWrite()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, unknown, first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(runId));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 1 }, 1, DueBeforeEveryWrite, T0.AddMinutes(1), first));

        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, first)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(2), T0.AddMinutes(3)));
        await summaries.MarkRunsDirtyAsync([runId]);
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, first)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(4)));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, first)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(5)));

        Assert.False(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 2 }, 1, DueBeforeEveryWrite, T0.AddMinutes(6), Guid.NewGuid()));
        Assert.Equal(
            [false, false],
            await summaries.WriteRunSummariesAsync(
                [
                    new(StartSummary(runId) with { Status = 3 }, 3, DueBeforeEveryWrite, Guid.NewGuid()),
                    new(StartSummary(unknown), 1, DueBeforeEveryWrite, Guid.NewGuid()),
                ],
                T0.AddMinutes(6)));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, first)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(7)));
        Assert.Equal([runId], await RunIdsAsync(store, summaries));

        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 4 }, 2, DueBeforeEveryWrite, T0.AddMinutes(8), second));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, second)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(9), T0.AddMinutes(10)));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 5 }, 2, DueBeforeEveryWrite, T0.AddMinutes(11), third));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, third)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(12), T0.AddMinutes(13)));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 6 }, 2, DueBeforeEveryWrite, T0.AddMinutes(14), walkFrom: null));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, WalkFrom: null)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(15), T0.AddMinutes(16)));
    }

    /// <summary>
    /// Certifies that a write of several runs decides each write on its own version and answers in the order of the
    /// writes: one call holds a write at the version its row was read at, a write at a version before a later mark,
    /// and a write for a run with no row. Each write has a version, a walk start, and summary values of its own, and
    /// only the first has no due time. The same three writes go in three orders, and each call returns true for the
    /// first write and false for the other two, in the order it was given them. Only the first write's row changes, to
    /// that write's values: it never goes stale, and after a mark a claim returns it with that write's walk start. The
    /// other row keeps its values, refresh time, versions, and walk start, and the run with no row gets none. An empty
    /// call returns an empty list and changes no row.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWriteOfSeveralRuns_DecidesEachWriteOnItsOwn_InTheOrderOfTheWrites()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (accepted, stale, unknown, staleWalk) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(accepted));
        await StartSummarizedRunAsync(index, StartSummary(stale));
        await summaries.MarkRunsDirtyAsync([accepted, stale]);
        await summaries.MarkRunsDirtyAsync([accepted]);
        var staleValues = StartSummary(stale) with { Status = 2 };
        Assert.True(await WriteOneSummaryAsync(summaries, staleValues, 2, DueBeforeEveryWrite, T0, staleWalk));
        RunSummaryWrite[] writes =
        [
            new(BatchValues(accepted, 0, endedAt: null), 3, DueAt: null, Guid.NewGuid()),
            new(BatchValues(stale, 1, endedAt: T0.AddSeconds(21)), 1, DueBeforeEveryWrite, Guid.NewGuid()),
            new(BatchValues(unknown, 2, endedAt: T0.AddSeconds(22)), 2, DueBeforeEveryWrite, Guid.NewGuid()),
        ];

        for (var turn = 0; turn < writes.Length; turn++)
        {
            RunSummaryWrite[] order = [.. writes.Skip(turn), .. writes.Take(turn)];
            Assert.Equal(order.Select(write => write == writes[0]), await summaries.WriteRunSummariesAsync(order, T0.AddMinutes(1 + turn)));
        }

        var rows = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId);
        Assert.True(new HashSet<Guid> { accepted, stale }.SetEquals(rows.Keys), "A write of several runs created a row for the run that had none.");
        Assert.Equal((writes[0].Summary, T0.AddMinutes(3)), (rows[accepted].Summary, rows[accepted].RefreshedAt));
        Assert.Equal((staleValues, T0), (rows[stale].Summary, rows[stale].RefreshedAt));
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(4)));
        Assert.Equal([new DirtyRunSummary(stale, "triage", 2, staleWalk)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(4), T0.AddMinutes(5)));
        await summaries.MarkRunsDirtyAsync([accepted]);
        Assert.Equal([new DirtyRunSummary(accepted, "triage-0", 4, writes[0].WalkFrom)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(5)));

        var before = await AllRunSummariesAsync(store, summaries);
        IReadOnlyList<bool>? empty = null;
        var thrown = await Record.ExceptionAsync(async () => empty = await summaries.WriteRunSummariesAsync([], T0.AddMinutes(6)));
        Assert.True(thrown is null, $"An empty write threw {thrown?.GetType().Name}: {thrown?.Message}");
        Assert.Empty(empty!);
        Assert.Equal(before, await AllRunSummariesAsync(store, summaries));
    }

    /// <summary>
    /// Certifies that a write that takes several runs at once stores each write on its own row. One call holds three
    /// writes the store accepts, each at a version of its own, with its own due time and walk start, and with summary
    /// values that differ from the other writes' in every value: one with no due time, one with a due
    /// time, and one at a version below a later mark, which leaves its row dirty. Each row then holds its own write's
    /// values and refresh time. A claim of dirty rows returns only the row the write left dirty, at its dirty version
    /// and with that write's walk start. A claim of stale rows returns only the row written with a due time, with that
    /// write's walk start. After a mark, a claim returns the row written with no due time, with that write's walk start.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWriteOfSeveralAcceptedRuns_StoresEachWriteOnItsOwnRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (noDueTime, dueTime, leftDirty) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var runId in new[] { noDueTime, dueTime, leftDirty })
        {
            await StartSummarizedRunAsync(index, StartSummary(runId));
        }
        await summaries.MarkRunsDirtyAsync([noDueTime, leftDirty]);
        await summaries.MarkRunsDirtyAsync([leftDirty]);
        await summaries.MarkRunsDirtyAsync([leftDirty]);
        RunSummaryWrite[] writes =
        [
            new(BatchValues(noDueTime, 0, endedAt: T0.AddSeconds(20)), 2, DueAt: null, Guid.NewGuid()),
            new(BatchValues(dueTime, 1, endedAt: null), 1, DueBeforeEveryWrite, Guid.NewGuid()),
            new(BatchValues(leftDirty, 2, endedAt: T0.AddSeconds(22)), 3, DueBeforeEveryWrite, Guid.NewGuid()),
        ];

        Assert.Equal([true, true, true], await summaries.WriteRunSummariesAsync(writes, T0.AddMinutes(1)));

        var rows = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId);
        Assert.Equal(
            writes.Select(write => (write.Summary, T0.AddMinutes(1))),
            writes.Select(write => (rows[write.Summary.RunId].Summary, rows[write.Summary.RunId].RefreshedAt)));
        Assert.Equal([new DirtyRunSummary(leftDirty, "triage-2", 4, writes[2].WalkFrom)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(2)));
        Assert.Equal([new DirtyRunSummary(dueTime, "triage-1", 1, writes[1].WalkFrom)], await ClaimStaleRowsAsync(summaries, T0.AddMinutes(3), T0.AddMinutes(3)));
        await summaries.MarkRunsDirtyAsync([noDueTime]);
        Assert.Contains(new DirtyRunSummary(noDueTime, "triage-0", 3, writes[0].WalkFrom), await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(4)));
    }

    /// <summary>
    /// Certifies that a write checks every write it is given before it writes any: a null list and a list that holds a
    /// null write throw an <see cref="ArgumentNullException"/>, a list with two writes of one run and a list with a
    /// summary that is not valid throw an <see cref="ArgumentException"/>, and a list with a version below 1 throws an
    /// <see cref="ArgumentOutOfRangeException"/>. A summary with an empty agent is not valid, and so is one with an
    /// unpaired UTF-16 surrogate, high or low, in a text. In each list the bad write comes after a write the store would
    /// accept, and the row of that write stays as it was. Given alone, that write is accepted.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWrite_ChecksEveryWriteBeforeItWritesAny()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        await StartSummarizedRunAsync(index, StartSummary(runId));
        RunSummaryWrite good = new(StartSummary(runId) with { Status = 1 }, 1, DueAt: null, Guid.NewGuid());
        Task<IReadOnlyList<bool>> WriteAsync(IReadOnlyList<RunSummaryWrite> writes) => summaries.WriteRunSummariesAsync(writes, T0.AddMinutes(1)).AsTask();

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await WriteAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await WriteAsync([good, null!]));
        await Assert.ThrowsAsync<ArgumentException>(async () => await WriteAsync([good, good with { Summary = good.Summary with { Status = 2 } }]));
        RunSummaryValues[] notValid =
        [
            StartSummary(Guid.NewGuid(), agent: ""),
            StartSummary(Guid.NewGuid()) with { Subject = "tick\uD83Det" },
            StartSummary(Guid.NewGuid()) with { Principal = "\uDE00alice" },
            StartSummary(Guid.NewGuid()) with { BudgetHold = ValidHold() with { Effect = "" } },
            StartSummary(Guid.NewGuid()) with { BudgetHold = ValidHold() with { ScopeValue = new string('v', store.Bounds.MaxGovernanceTextLength + 1) } },
            StartSummary(Guid.NewGuid()) with { BudgetHold = ValidHold() with { Unit = "usd\0cents" } },
            StartSummary(Guid.NewGuid()) with { BudgetHold = ValidHold() with { ScopeKey = "ten\uD83Dant" } },
        ];
        foreach (var summary in notValid)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await WriteAsync([good, new(summary, 1, null, null)]));
        }
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await WriteAsync([good, new(StartSummary(Guid.NewGuid()), 0, null, null)]));

        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal((StartSummary(runId), T0), (row.Summary, row.RefreshedAt));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(2)));
        Assert.Equal([true], await WriteAsync([good]));
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(3)));
    }

    /// <summary>
    /// Certifies that a write of more than <see cref="StoreBounds.MaxMonitorPageSize"/> writes throws an
    /// <see cref="ArgumentException"/> and writes none of them, and that a write of exactly that many is accepted: it
    /// returns true for each write, and each row then holds its write's values and refresh time and is clean.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWrite_TakesUpToTheCap_AndRejectsMore()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var cap = store.Bounds.MaxMonitorPageSize;
        var runId = Guid.NewGuid();
        await StartSummarizedRunAsync(index, StartSummary(runId));
        RunSummaryWrite[] tooMany =
        [
            new(StartSummary(runId) with { Status = 1 }, 1, DueAt: null, WalkFrom: null),
            .. Enumerable.Range(0, cap).Select(_ => new RunSummaryWrite(StartSummary(Guid.NewGuid()), 1, DueAt: null, WalkFrom: null)),
        ];

        await Assert.ThrowsAsync<ArgumentException>(async () => await summaries.WriteRunSummariesAsync(tooMany, T0.AddMinutes(1)));
        var untouched = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal((StartSummary(runId), T0), (untouched.Summary, untouched.RefreshedAt));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));

        var full = new List<RunSummaryWrite>();
        while (full.Count < cap)
        {
            var id = Guid.NewGuid();
            await StartSummarizedRunAsync(index, StartSummary(id, agent: "full"));
            full.Add(new RunSummaryWrite(StartSummary(id, agent: "full") with { Status = 1 }, 1, DueAt: null, WalkFrom: null));
        }
        IReadOnlyList<bool> written = [];
        var thrown = await Record.ExceptionAsync(async () => written = await summaries.WriteRunSummariesAsync(full, T0.AddMinutes(2)));
        Assert.True(thrown is null, $"A write of exactly the cap threw {thrown?.GetType().Name}: {thrown?.Message}");
        Assert.True(written.Count == cap && written.All(accepted => accepted), "A write of exactly the cap did not return true for each of its writes.");
        var rows = await AllRunSummariesAsync(store, summaries, new() { Agent = "full" });
        Assert.True(
            rows.Count == cap && rows.All(row => row.Summary.Status == 1 && row.RefreshedAt == T0.AddMinutes(2)),
            "A write of exactly the cap did not store each of its writes.");
        Assert.Empty(await summaries.ClaimDirtyRunSummariesAsync(
            new() { Agents = ["full"], RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = cap }, T0.AddMinutes(3)));
    }

    private static RunSummaryBudgetHold ValidHold() => new()
    {
        Effect = "payments.refund", ScopeKey = "$run", ScopeValue = Guid.Empty.ToString("D"), Unit = "usd-cents", Bound = 60_000, Since = T0,
    };

    /// <summary>
    /// Certifies that a write stores the budget hold of its summary as given and that a later write replaces or clears
    /// it. One write of three runs holds a hold with a bound, the longest texts, and non-ASCII text; a hold with no
    /// bound; and no hold. Each row then lists its own write's hold, each value of it, the wait time of the hold to the
    /// tick. The hold changes no filter and no count: a filter by status and wait reason lists the three rows, and the
    /// grouped count counts them as one group. A later write of each run replaces the first hold with one whose every
    /// value differs, gives the run with no bound a bound, and clears the hold of the third run with a write that has
    /// none, so its row lists no hold.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWriteStoresItsBudgetHoldAsGiven_AndAWriteWithoutOneClearsIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (bounded, unbounded, cleared) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var runId in new[] { bounded, unbounded, cleared })
        {
            await StartSummarizedRunAsync(index, StartSummary(runId));
        }
        var max = store.Bounds.MaxGovernanceTextLength;
        RunSummaryValues Held(Guid runId, RunSummaryBudgetHold? hold)
            => StartSummary(runId) with { Status = 2, WaitReason = 6, WaitingSince = hold?.Since ?? T0.AddSeconds(5), Attention = true, BudgetHold = hold };
        var first = new RunSummaryBudgetHold
        {
            Effect = new string('e', max), ScopeKey = "tenánt", ScopeValue = "acme ✓ 😀", Unit = new string('u', max), Bound = long.MaxValue,
            Since = T0.AddTicks(12_345_678),
        };
        var noBound = ValidHold() with { ScopeKey = "$all", ScopeValue = "*", Bound = null, Since = T0.AddTicks(-7) };
        RunSummaryWrite[] writes =
        [
            new(Held(bounded, first), 1, DueAt: null, WalkFrom: null),
            new(Held(unbounded, noBound), 1, DueAt: null, WalkFrom: null),
            new(Held(cleared, ValidHold() with { Since = T0.AddSeconds(3) }), 1, DueAt: null, WalkFrom: null),
        ];

        Assert.Equal([true, true, true], await summaries.WriteRunSummariesAsync(writes, T0.AddMinutes(1)));

        var rows = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId, row => row.Summary);
        foreach (var write in writes)
        {
            Assert.Equal(write.Summary.BudgetHold, rows[write.Summary.RunId].BudgetHold);
            Assert.Equal(write.Summary, rows[write.Summary.RunId]);
        }
        Assert.True(
            new HashSet<Guid> { bounded, unbounded, cleared }.SetEquals(await RunIdsAsync(store, summaries, new() { Status = 2, WaitReason = 6 })),
            "A filter by status and wait reason did not list exactly the three rows with and without a budget hold.");
        Assert.Equal([new RunSummaryGroupCount(2, 6, true, 3)], await summaries.CountRunSummaryGroupsAsync(new() { Attention = true }, 10));
        Assert.Equal(3, await summaries.CountRunSummariesAsync(new() { Status = 2, WaitReason = 6, Attention = true }, 10));

        await summaries.MarkRunsDirtyAsync([bounded, unbounded, cleared]);
        var second = new RunSummaryBudgetHold
        {
            Effect = "payments.charge", ScopeKey = "$definition", ScopeValue = "triage", Unit = "tokens", Bound = 0, Since = T0.AddTicks(87_654_321),
        };
        RunSummaryWrite[] later =
        [
            new(Held(bounded, second), 2, DueAt: null, WalkFrom: null),
            new(Held(unbounded, noBound with { Bound = 48_000 }), 2, DueAt: null, WalkFrom: null),
            new(Held(cleared, hold: null), 2, DueAt: null, WalkFrom: null),
        ];

        Assert.Equal([true, true, true], await summaries.WriteRunSummariesAsync(later, T0.AddMinutes(2)));

        var reread = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId, row => row.Summary);
        foreach (var write in later)
        {
            Assert.Equal(write.Summary.BudgetHold, reread[write.Summary.RunId].BudgetHold);
            Assert.Equal(write.Summary, reread[write.Summary.RunId]);
        }
    }
}
