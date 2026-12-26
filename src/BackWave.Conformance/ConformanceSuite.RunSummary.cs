using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private static readonly DateTimeOffset DueBeforeEveryWrite = DateTimeOffset.MinValue;

    private bool ProvidesRunSummary(
        IJobStore store, [NotNullWhen(true)] out IAgentRunSummaryStore? summaries, [NotNullWhen(true)] out IRunIndexStore? index,
        [CallerMemberName] string clause = "")
    {
        summaries = store as IAgentRunSummaryStore;
        index = store as IRunIndexStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.RunSummary);
        if (declared && summaries is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.RunSummary}, but the store does "
                + $"not implement {nameof(IAgentRunSummaryStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.RunSummary} from {nameof(Capabilities)}.");
        }
        if (summaries is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IAgentRunSummaryStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.RunSummary}. Add {ConformanceCapabilities.RunSummary} to "
                + $"{nameof(Capabilities)}.");
        }
        if (summaries is not null && index is null)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IAgentRunSummaryStore)} but not {nameof(IRunIndexStore)}. A run "
                + "start writes the summary row, so a store that keeps run summaries must index runs.");
        }
        return Declares(ConformanceCapabilities.RunSummary, clause);
    }

    private static RunSummaryValues StartSummary(Guid runId, string agent = "triage", DateTimeOffset? startedAt = null) => new()
    {
        RunId = runId,
        Segment = runId,
        Agent = agent,
        Version = 3,
        Principal = "alice",
        Subject = "ticket-7",
        Status = 0,
        StartedAt = startedAt ?? T0,
    };

    private static async Task StartSummarizedRunAsync(
        IRunIndexStore index, RunSummaryValues summary, DateTimeOffset? now = null, params RunAttribute[] attributes)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(summary.RunId, [WorkflowMember(dueTime: T0.AddDays(1))]), now ?? T0, BlobAddress(70), BlobContent(4),
            [RunRow(summary.RunId), .. attributes], summary: summary));

    private static RunAttribute RunRow(Guid runId) => new(RunAttribute.RunKey, runId.ToString("D"));

    private static RunSummaryCursor CursorOf(RunSummaryRow row) => new(row.Summary.StartedAt, row.Summary.RunId);

    private static async Task<List<RunSummaryRow>> AllRunSummariesAsync(
        IJobStore store, IAgentRunSummaryStore summaries, RunSummaryFilter? filter = null)
    {
        var rows = new List<RunSummaryRow>();
        RunSummaryCursor? after = null;
        while (await summaries.ListRunSummariesAsync(new() { Filter = filter ?? new(), After = after, Limit = store.Bounds.MaxMonitorPageSize })
            is { Count: > 0 } page)
        {
            rows.AddRange(page);
            after = CursorOf(page[^1]);
        }
        return rows;
    }

    /// <summary>
    /// Claims every dirty row at <paramref name="now"/>. A claimed row stays dirty, so the next call returns it again.
    /// </summary>
    private static async Task<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRowsAsync(IJobStore store, IAgentRunSummaryStore summaries, DateTimeOffset now)
        => await summaries.ClaimDirtyRunSummariesAsync(
            new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = store.Bounds.MaxMonitorPageSize }, now);

    private static async Task<bool> WriteOneSummaryAsync(
        IAgentRunSummaryStore summaries, RunSummaryValues summary, long version, DateTimeOffset? dueAt, DateTimeOffset now, Guid? walkFrom = null)
        => Assert.Single(await summaries.WriteRunSummariesAsync([new RunSummaryWrite(summary, version, dueAt, walkFrom)], now));

    private static async Task<HashSet<Guid>> RunIdsAsync(IJobStore store, IAgentRunSummaryStore summaries, RunSummaryFilter? filter = null)
        => [.. (await AllRunSummariesAsync(store, summaries, filter)).Select(row => row.Summary.RunId)];

    /// <summary>
    /// Certifies that a run start with a summary writes its row dirty, at dirty version 1, with every start value as
    /// given, the longest texts and a non-ASCII one included, and the start instant as its refresh time; and that a
    /// start without a summary writes no row.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARunStart_WritesTheRowDirtyWithTheStartValues()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var max = store.Bounds.MaxGovernanceTextLength;
        var summary = StartSummary(runId, agent: new string('a', max), startedAt: T0.AddTicks(-12_345)) with
        {
            Principal = new string('p', max),
            Subject = "tickét-7 ✓",
            ParentRunId = Guid.NewGuid(),
            Status = 2,
            WaitReason = 4,
            WaitingSince = T0.AddTicks(-678),
            Attention = true,
            FailureReason = new string('f', RunSummaryValues.MaxFailureReasonLength),
            NodeExecutions = 3,
        };

        await StartSummarizedRunAsync(index, summary, now: T0.AddSeconds(1));

        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal(summary, row.Summary);
        Assert.Equal(T0.AddSeconds(1), row.RefreshedAt);
        Assert.Equal([new DirtyRunSummary(runId, summary.Agent, 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        Assert.Equal(1, await summaries.CountRunSummariesAsync(new(), 10));

        var plain = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(plain, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(70), BlobContent(4), [RunRow(plain)]));
        Assert.Equal([runId], await RunIdsAsync(store, summaries));
    }

    /// <summary>
    /// Certifies that a rejected run start writes no row: a second start of an existing run leaves the first run's
    /// row as it is, and a workflow the store rejects, a state blob over the cap, and an append write none.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARejectedRunStart_WritesNoRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var first = StartSummary(runId, agent: "first");
        await StartSummarizedRunAsync(index, first);

        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember()]), T0.AddSeconds(5), BlobAddress(71), BlobContent(4), [RunRow(runId)],
            summary: StartSummary(runId, agent: "second", startedAt: T0.AddSeconds(5))));

        var rejected = Guid.NewGuid();
        Assert.NotEqual(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(rejected, [WorkflowMember(), WorkflowMember() with { Parents = [Guid.NewGuid()] }]), T0, BlobAddress(71), BlobContent(4),
            [RunRow(rejected)], summary: StartSummary(rejected)));

        var tooLarge = Guid.NewGuid();
        await Assert.ThrowsAsync<StateBlobTooLargeException>(async () => await index.StartRunAsync(
            Workflow(tooLarge, [WorkflowMember()]), T0, BlobAddress(71), BlobContent(store.Bounds.MaxStateBlobBytes + 1),
            [RunRow(tooLarge)], summary: StartSummary(tooLarge)));

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await index.StartRunAsync(
            Workflow(runId, [WorkflowMember()], isAppend: true), T0, BlobAddress(71), BlobContent(4), [RunRow(runId)],
            summary: StartSummary(runId, agent: "append")));

        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal(first, row.Summary);
        Assert.Equal([new DirtyRunSummary(runId, "first", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
    }

    /// <summary>
    /// Certifies that a start whose summary names another run or another segment, or is not valid, throws an
    /// <see cref="ArgumentException"/> and writes nothing: no workflow and no row. A summary is not valid when a text is
    /// too long or holds the NUL character or an unpaired UTF-16 surrogate, high or low, when the agent is empty, or
    /// when the node executions are negative. A start's summary has no budget hold, so one with a hold throws too.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AStartWhoseSummaryNamesAnotherRunOrIsNotValid_ThrowsAndWritesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var max = store.Bounds.MaxGovernanceTextLength;
        Func<Guid, RunSummaryValues>[] wrong =
        [
            runId => StartSummary(Guid.NewGuid()) with { Segment = runId },
            runId => StartSummary(runId) with { Segment = Guid.NewGuid() },
            runId => StartSummary(runId, agent: ""),
            runId => StartSummary(runId, agent: new string('a', max + 1)),
            runId => StartSummary(runId) with { Principal = new string('p', max + 1) },
            runId => StartSummary(runId) with { FailureReason = new string('f', RunSummaryValues.MaxFailureReasonLength + 1) },
            runId => StartSummary(runId) with { NodeExecutions = -1 },
            runId => StartSummary(runId, agent: "tri\0age"),
            runId => StartSummary(runId) with { Principal = "al\0ice" },
            runId => StartSummary(runId) with { Subject = "tick\0et" },
            runId => StartSummary(runId) with { FailureReason = "bo\0om" },
            runId => StartSummary(runId, agent: "triage\uD83D"),
            runId => StartSummary(runId) with { Principal = "\uDE00alice" },
            runId => StartSummary(runId) with { Subject = "tick\uD83Det" },
            runId => StartSummary(runId) with { FailureReason = "bo\uDE00om" },
            runId => StartSummary(runId) with { BudgetHold = ValidHold() },
        ];

        foreach (var summary in wrong)
        {
            var runId = Guid.NewGuid();
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await index.StartRunAsync(
                Workflow(runId, [WorkflowMember()]), T0, BlobAddress(72), BlobContent(4), [RunRow(runId)], summary: summary(runId)));
            Assert.Null(await store.GetWorkflowAsync(runId));
        }
        Assert.Empty(await AllRunSummariesAsync(store, summaries));
        Assert.Equal(0, await summaries.CountRunSummariesAsync(new(), 10));
    }

    /// <summary>
    /// Certifies that a run start interrupted before commit writes no row, and that a retried start writes it.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARunStartInterruptedBeforeCommit_WritesNoRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var armed = await CreateFaultArmedStoreAsync("run-start");
        if (!Provided(ConformanceCapabilities.FaultInjection, armed, nameof(CreateFaultArmedStoreAsync)))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var workflow = Workflow(runId, [WorkflowMember()]);
        var summary = StartSummary(runId);

        await Assert.ThrowsAsync<FaultInjectedException>(async () => await ((IRunIndexStore)armed).StartRunAsync(
            workflow, T0, BlobAddress(73), BlobContent(4), [RunRow(runId)], summary: summary));
        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Empty(await AllRunSummariesAsync(store, summaries));

        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(workflow, T0, BlobAddress(73), BlobContent(4), [RunRow(runId)], summary: summary));
        Assert.Equal(summary, Assert.Single(await AllRunSummariesAsync(store, summaries)).Summary);
    }

    /// <summary>
    /// Certifies that the row of a run started in the caller's transaction commits and rolls back with it: a
    /// rolled-back start and a disposed one write no row, and a committed start writes it dirty.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ARunStartCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        async Task StartAsync(Guid runId, System.Data.Common.DbTransaction transaction)
            => Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(runId, [WorkflowMember()]), T0, BlobAddress(74), BlobContent(4), [RunRow(runId)],
                summary: StartSummary(runId), transaction: transaction));

        var rolledBack = Guid.NewGuid();
        using (var transaction = BeginTransaction(store))
        {
            await StartAsync(rolledBack, transaction);
            transaction.Rollback();
        }
        Assert.Empty(await AllRunSummariesAsync(store, summaries));

        using (var transaction = BeginTransaction(store))
        {
            await StartAsync(Guid.NewGuid(), transaction);
        }
        Assert.Empty(await AllRunSummariesAsync(store, summaries));

        var committed = Guid.NewGuid();
        using (var transaction = BeginTransaction(store))
        {
            await StartAsync(committed, transaction);
            transaction.Commit();
        }
        Assert.Equal(StartSummary(committed), Assert.Single(await AllRunSummariesAsync(store, summaries)).Summary);
        Assert.Equal([new DirtyRunSummary(committed, "triage", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
    }

    /// <summary>
    /// Certifies that a mark increments a row's dirty version once per call, also when the call repeats the run's
    /// id; that an id with no row is skipped and creates none; that an empty mark marks nothing; and that a mark of
    /// more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids throws an <see cref="ArgumentException"/> and marks
    /// nothing, while a mark of exactly that many ids is accepted and makes each of their rows dirty once.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AMark_MakesARowDirtyOncePerCall()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var summary = StartSummary(runId);
        await StartSummarizedRunAsync(index, summary);
        Assert.True(await WriteOneSummaryAsync(summaries, summary, 1, DueBeforeEveryWrite, T0));
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));

        var unknown = Guid.NewGuid();
        await summaries.MarkRunsDirtyAsync([runId, unknown, runId]);
        Assert.Equal([new DirtyRunSummary(runId, "triage", 2, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        await summaries.MarkRunsDirtyAsync([runId]);
        await summaries.MarkRunsDirtyAsync([]);
        Assert.Equal([new DirtyRunSummary(runId, "triage", 3, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        Assert.Equal([runId], await RunIdsAsync(store, summaries));

        Guid[] tooMany = [runId, .. Enumerable.Range(0, store.Bounds.MaxMonitorPageSize).Select(_ => Guid.NewGuid())];
        await Assert.ThrowsAsync<ArgumentException>(async () => await summaries.MarkRunsDirtyAsync(tooMany));
        Assert.Equal([new DirtyRunSummary(runId, "triage", 3, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));

        var full = new HashSet<Guid>();
        while (full.Count < store.Bounds.MaxMonitorPageSize)
        {
            var id = Guid.NewGuid();
            await StartSummarizedRunAsync(index, StartSummary(id, agent: "full"));
            full.Add(id);
        }
        var thrown = await Record.ExceptionAsync(async () => await summaries.MarkRunsDirtyAsync(full));
        Assert.True(thrown is null, $"A mark of exactly the cap threw {thrown?.GetType().Name}: {thrown?.Message}");
        var marked = await summaries.ClaimDirtyRunSummariesAsync(
            new() { Agents = ["full"], RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = full.Count }, T0.AddMinutes(1));
        Assert.True(
            full.SetEquals(marked.Select(row => row.RunId)) && marked.All(row => row.Version == 2),
            "A mark of exactly the cap did not make each row it names dirty once.");
    }

    /// <summary>
    /// Certifies that a write at the version the refresher read stores every value it is given, each one changed from
    /// the start values, a principal of the longest length and a subject with non-ASCII text, a surrogate pair, a
    /// quote, and a backslash included, and its refresh time, and cleans the row; and that a write at a version read
    /// before a later mark stores its values and refresh time too but leaves the row dirty at the later version.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AWriteAtTheReadVersion_CleansTheRow_AndAMarkAfterTheReadKeepsItDirty()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        await StartSummarizedRunAsync(index, StartSummary(runId));

        var read = Assert.Single(await ClaimDirtyRowsAsync(store, summaries, T0.AddSeconds(30)));
        var first = new RunSummaryValues
        {
            RunId = runId,
            Segment = Guid.NewGuid(),
            Agent = "triage-2",
            Version = 4,
            Principal = new string('b', store.Bounds.MaxGovernanceTextLength),
            Subject = "tickét-8 \"✓\" \\ 😀",
            ParentRunId = Guid.NewGuid(),
            Status = 1,
            WaitReason = 2,
            WaitingSince = T0.AddSeconds(40),
            Attention = true,
            FailureReason = "the model refused",
            NodeExecutions = 2,
            StartedAt = T0.AddSeconds(1),
            EndedAt = T0.AddSeconds(50),
            BudgetHold = new()
            {
                Effect = "payments.refund", ScopeKey = "tenant", ScopeValue = "acme", Unit = "usd-cents", Bound = 60_000, Since = T0.AddSeconds(40),
            },
        };
        foreach (var value in typeof(RunSummaryValues).GetProperties().Where(candidate => candidate.Name != nameof(RunSummaryValues.RunId)))
        {
            Assert.False(
                Equals(value.GetValue(StartSummary(runId)), value.GetValue(first)),
                $"This clause must write a value other than the start value for every value of a summary; it leaves {value.Name}.");
        }
        Assert.True(await WriteOneSummaryAsync(summaries, first, read.Version, DueBeforeEveryWrite, T0.AddMinutes(1)));
        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal(first, row.Summary);
        Assert.Equal(T0.AddMinutes(1), row.RefreshedAt);
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));

        await summaries.MarkRunsDirtyAsync([runId]);
        var reread = Assert.Single(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        await summaries.MarkRunsDirtyAsync([runId]);
        var second = first with { Status = 2, WaitReason = 1, WaitingSince = T0.AddMinutes(2), NodeExecutions = 3 };
        Assert.True(await WriteOneSummaryAsync(summaries, second, reread.Version, DueBeforeEveryWrite, T0.AddMinutes(2)));
        var dirty = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal((second, T0.AddMinutes(2)), (dirty.Summary, dirty.RefreshedAt));
        Assert.Equal([new DirtyRunSummary(runId, "triage-2", reread.Version + 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(2)));

        Assert.True(await WriteOneSummaryAsync(summaries, second, reread.Version + 1, DueBeforeEveryWrite, T0.AddMinutes(3)));
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(3)));
    }

    /// <summary>
    /// Certifies that a stale write is refused: after a write at a later version, a write at an earlier one returns
    /// false and the row keeps the later values and refresh time. A write at a version above the row's dirty version
    /// returns false and leaves the row dirty as it was. A write for a run with no row returns false and
    /// creates none, a version below 1 throws an <see cref="ArgumentOutOfRangeException"/>, and a summary that is not
    /// valid throws an <see cref="ArgumentException"/>, each leaving the row as it was.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AStaleWrite_IsRefused_AndAWriteNeverCreatesARow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        await StartSummarizedRunAsync(index, StartSummary(runId));
        var stale = Assert.Single(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        await summaries.MarkRunsDirtyAsync([runId]);
        var newer = Assert.Single(await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(1)));
        var later = StartSummary(runId) with { Status = 3, NodeExecutions = 4 };
        Assert.True(await WriteOneSummaryAsync(summaries, later, newer.Version, DueBeforeEveryWrite, T0.AddMinutes(2)));

        Assert.False(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Status = 1 }, stale.Version, DueBeforeEveryWrite, T0.AddMinutes(3)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await WriteOneSummaryAsync(summaries, StartSummary(runId), 0, DueBeforeEveryWrite, T0.AddMinutes(3)));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await WriteOneSummaryAsync(
            summaries, StartSummary(runId, agent: ""), newer.Version, DueBeforeEveryWrite, T0.AddMinutes(3)));
        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal(later, row.Summary);
        Assert.Equal(T0.AddMinutes(2), row.RefreshedAt);

        var unknown = Guid.NewGuid();
        Assert.False(await WriteOneSummaryAsync(summaries, StartSummary(unknown), 1, DueBeforeEveryWrite, T0.AddMinutes(3)));
        Assert.Equal([runId], await RunIdsAsync(store, summaries));
        Assert.Equal(1, await summaries.CountRunSummariesAsync(new(), 10));

        // A clean version above the dirty version would hide the next marks, so the row would never be dirty again.
        var ahead = Guid.NewGuid();
        await StartSummarizedRunAsync(index, StartSummary(ahead));
        Assert.False(await WriteOneSummaryAsync(summaries, StartSummary(ahead) with { Status = 5 }, 2, DueBeforeEveryWrite, T0.AddMinutes(3)));
        var unchanged = Assert.Single(await AllRunSummariesAsync(store, summaries), row => row.Summary.RunId == ahead);
        Assert.Equal((StartSummary(ahead), T0), (unchanged.Summary, unchanged.RefreshedAt));
        Assert.Equal([new DirtyRunSummary(ahead, "triage", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(4)));
    }

    /// <summary>
    /// Certifies that a set-aside deletes the row of a run that no workflow indexes under <c>$run</c>, and keeps the row
    /// of a run that a workflow still indexes, also when only a later segment does: its values, versions, and walk start
    /// stay as they were, so a dirty row stays dirty and a clean one clean, and its refresh time becomes the given
    /// instant, so a claim takes a dirty row after the dirty rows refreshed before that instant. An id with no row
    /// changes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ASetAside_DeletesTheRowOfARunNoWorkflowIndexes_AndMovesAnyOtherRowBack()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (orphan, live, laterSegmentOnly, earlier, liveWalk) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(orphan, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(77), BlobContent(4), [new("tenant", "acme")],
            summary: StartSummary(orphan)));
        await StartSummarizedRunAsync(index, StartSummary(live));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(live), 1, DueBeforeEveryWrite, T0, liveWalk));
        await summaries.MarkRunsDirtyAsync([live]);
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(laterSegmentOnly, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(77), BlobContent(4), [],
            summary: StartSummary(laterSegmentOnly)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(77), BlobContent(4), [RunRow(laterSegmentOnly)]));
        await StartSummarizedRunAsync(index, StartSummary(earlier), now: T0.AddSeconds(1));

        Assert.True(await summaries.SetAsideRunSummaryAsync(orphan, T0.AddMinutes(1)));
        Assert.False(await summaries.SetAsideRunSummaryAsync(live, T0.AddMinutes(1)));
        Assert.False(await summaries.SetAsideRunSummaryAsync(laterSegmentOnly, T0.AddMinutes(2)));
        Assert.False(await summaries.SetAsideRunSummaryAsync(orphan, T0.AddMinutes(2)));
        Assert.False(await summaries.SetAsideRunSummaryAsync(Guid.NewGuid(), T0.AddMinutes(2)));

        var rows = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId);
        Assert.True(new HashSet<Guid> { live, laterSegmentOnly, earlier }.SetEquals(rows.Keys), "The set-aside did not delete exactly the orphaned row.");
        Assert.Equal((StartSummary(live), T0.AddMinutes(1)), (rows[live].Summary, rows[live].RefreshedAt));
        Assert.Equal((StartSummary(laterSegmentOnly), T0.AddMinutes(2)), (rows[laterSegmentOnly].Summary, rows[laterSegmentOnly].RefreshedAt));
        Assert.Equal(3, await summaries.CountRunSummariesAsync(new(), 10));
        Assert.Equal(
            [new DirtyRunSummary(earlier, "triage", 1, WalkFrom: null), new DirtyRunSummary(live, "triage", 2, liveWalk), new DirtyRunSummary(laterSegmentOnly, "triage", 1, WalkFrom: null)],
            await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(3)));

        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(live) with { Status = 1 }, 2, DueBeforeEveryWrite, T0.AddMinutes(3)));
        Assert.False(await summaries.SetAsideRunSummaryAsync(live, T0.AddMinutes(4)));
        Assert.True(
            new HashSet<Guid> { earlier, laterSegmentOnly }.SetEquals((await ClaimDirtyRowsAsync(store, summaries, T0.AddMinutes(5))).Select(row => row.RunId)),
            "A set-aside made a clean row dirty.");
        Assert.Equal(StartSummary(live) with { Status = 1 }, Assert.Single(await AllRunSummariesAsync(store, summaries), row => row.Summary.RunId == live).Summary);
    }

    /// <summary>The rows of one copy in the claim order clause, under two agents of the copy's own.</summary>
    private sealed record ClaimOrderRows(string A, string B, Guid DirtyOld, Guid DirtyOther, Guid DirtyNew, Guid EndedDirty, Guid Stale1, Guid Stale2);

    /// <summary>
    /// Certifies the groups and the order of a claim: the dirty rows, ended ones included, come first, oldest refresh
    /// first, then the live clean rows whose stale instant is strictly before <see cref="DirtyRunSummaryQuery.StaleBefore"/>,
    /// earliest stale instant first. Each write here gives a due time before the write, so a clean row goes stale from
    /// its refresh time. An ended clean row and a recently refreshed one are never claimed; a stale row comes back at
    /// its clean version and a write at it is accepted; the agents filter is exact and an empty one claims nothing;
    /// and the limit takes the first rows of that order. A claim moves the rows it takes, so each claim takes from a
    /// copy of its own: the same rows under two agents of their own.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_TakesDirtyRowsBeforeStaleOnes_OldestRefreshFirst()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var copies = 0;
        async Task<ClaimOrderRows> CopyAsync()
        {
            var copy = copies++;
            var rows = new ClaimOrderRows($"a{copy}", $"b{copy}", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            async Task StartAsync(Guid runId, string agent, int startSecond, int? writeSecond = null, bool ended = false, bool mark = false)
            {
                await StartSummarizedRunAsync(index, StartSummary(runId, agent), now: T0.AddSeconds(startSecond));
                if (writeSecond is { } second)
                {
                    var written = StartSummary(runId, agent) with { EndedAt = ended ? T0.AddSeconds(second) : null };
                    Assert.True(await WriteOneSummaryAsync(summaries, written, 1, DueBeforeEveryWrite, T0.AddSeconds(second)));
                }
                if (mark)
                {
                    await summaries.MarkRunsDirtyAsync([runId]);
                }
            }
            await StartAsync(rows.DirtyNew, rows.A, 2);
            await StartAsync(rows.Stale2, rows.A, 0, writeSecond: 11);
            await StartAsync(rows.DirtyOld, rows.A, 0);
            await StartAsync(Guid.NewGuid(), rows.A, 0, writeSecond: 30);
            await StartAsync(rows.EndedDirty, rows.A, 0, writeSecond: 13, ended: true, mark: true);
            await StartAsync(rows.Stale1, rows.A, 0, writeSecond: 10);
            await StartAsync(rows.DirtyOther, rows.B, 1);
            await StartAsync(Guid.NewGuid(), rows.A, 0, writeSecond: 12, ended: true);
            return rows;
        }
        async Task<IReadOnlyList<DirtyRunSummary>> ClaimAsync(int staleSecond, IReadOnlyCollection<string>? agents, int limit = 100)
            => await summaries.ClaimDirtyRunSummariesAsync(
                new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = T0.AddSeconds(staleSecond), Agents = agents, Limit = limit }, T0.AddMinutes(1));
        static IEnumerable<Guid> Ids(IReadOnlyList<DirtyRunSummary> rows) => rows.Select(row => row.RunId);

        var every = await CopyAsync();
        Assert.Equal(
            [
                new DirtyRunSummary(every.DirtyOld, every.A, 1, WalkFrom: null), new DirtyRunSummary(every.DirtyOther, every.B, 1, WalkFrom: null),
                new DirtyRunSummary(every.DirtyNew, every.A, 1, WalkFrom: null), new DirtyRunSummary(every.EndedDirty, every.A, 2, WalkFrom: null),
                new DirtyRunSummary(every.Stale1, every.A, 1, WalkFrom: null), new DirtyRunSummary(every.Stale2, every.A, 1, WalkFrom: null),
            ],
            await ClaimAsync(20, agents: null));
        var one = await CopyAsync();
        Assert.Equal([one.DirtyOld, one.DirtyNew, one.EndedDirty, one.Stale1, one.Stale2], Ids(await ClaimAsync(20, [one.A])));
        var other = await CopyAsync();
        Assert.Equal([other.DirtyOther], Ids(await ClaimAsync(20, [other.B, "c"])));
        var cased = await CopyAsync();
        Assert.Empty(await ClaimAsync(20, [cased.A.ToUpperInvariant(), cased.B.ToUpperInvariant()]));
        Assert.Empty(await ClaimAsync(20, []));
        var cut = await CopyAsync();
        Assert.Equal([cut.DirtyOld, cut.DirtyOther, cut.DirtyNew, cut.EndedDirty, cut.Stale1], Ids(await ClaimAsync(11, [cut.A, cut.B])));
        var limited = await CopyAsync();
        Assert.Equal([limited.DirtyOld, limited.DirtyOther], Ids(await ClaimAsync(20, [limited.A, limited.B], limit: 2)));
        var written = await CopyAsync();
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(written.Stale1, written.A), 1, DueBeforeEveryWrite, T0.AddSeconds(21)));
        Assert.Equal(
            [written.DirtyOld, written.DirtyOther, written.DirtyNew, written.EndedDirty, written.Stale2],
            Ids(await ClaimAsync(20, [written.A, written.B])));
    }

    /// <summary>
    /// Certifies that a claim leaves out each dirty row, live or ended, refreshed at or after
    /// <see cref="DirtyRunSummaryQuery.RefreshedBefore"/>, a row whose run start is its last refresh included, and
    /// takes a dirty row refreshed a tick before it; and that the instant does not apply to the live clean rows,
    /// which <see cref="DirtyRunSummaryQuery.StaleBefore"/> alone selects. Each claim takes from a copy of its own:
    /// the same rows under an agent of their own.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_LeavesOutADirtyRowRefreshedAtOrAfterTheRefreshedBeforeInstant()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var cut = T0.AddSeconds(10);
        var copies = 0;
        async Task<IEnumerable<string>> ClaimACopyAsync(DateTimeOffset refreshedBefore, DateTimeOffset staleBefore)
        {
            var agent = $"r{copies++}";
            async Task RefreshedAsync(string name, DateTimeOffset refreshedAt, bool ended = false, bool mark = true)
            {
                var summary = StartSummary(Guid.NewGuid(), agent) with { Subject = name };
                await StartSummarizedRunAsync(index, summary);
                Assert.True(await WriteOneSummaryAsync(summaries, summary with { EndedAt = ended ? refreshedAt : null }, 1, DueBeforeEveryWrite, refreshedAt));
                if (mark)
                {
                    await summaries.MarkRunsDirtyAsync([summary.RunId]);
                }
            }
            await RefreshedAsync("endedBefore", cut.AddTicks(-2), ended: true);
            await RefreshedAsync("before", cut.AddTicks(-1));
            await RefreshedAsync("at", cut);
            await RefreshedAsync("endedAfter", cut.AddTicks(1), ended: true);
            await RefreshedAsync("after", cut.AddSeconds(1));
            await RefreshedAsync("stale", cut.AddSeconds(2), mark: false);
            await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid(), agent) with { Subject = "started" }, now: cut.AddSeconds(3));
            var names = (await AllRunSummariesAsync(store, summaries, new() { Agent = agent })).ToDictionary(row => row.Summary.RunId, row => row.Summary.Subject!);
            var claimed = await summaries.ClaimDirtyRunSummariesAsync(
                new() { Agents = [agent], RefreshedBefore = refreshedBefore, StaleBefore = staleBefore }, cut.AddMinutes(1));
            return claimed.Select(row => names[row.RunId]);
        }

        Assert.Equal(["endedBefore", "before", "stale"], await ClaimACopyAsync(cut, staleBefore: cut.AddSeconds(3)));
        Assert.Equal(["endedBefore", "before", "at"], await ClaimACopyAsync(cut.AddTicks(1), staleBefore: T0));
        Assert.Equal(["endedBefore", "before", "at", "endedAfter", "after", "started"], await ClaimACopyAsync(cut.AddSeconds(4), staleBefore: T0));
        Assert.Equal(["stale"], await ClaimACopyAsync(T0, staleBefore: cut.AddSeconds(3)));
    }

    /// <summary>
    /// Certifies that a claim sets the refresh time of each row it returns to the claim instant, a dirty row and a
    /// stale one alike, and leaves the refresh time of each row it does not return: a row past the limit, a row of
    /// another agent, and a row that needs no refresh.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_SetsTheRefreshTimeOfEachRowItReturns()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (dirty, stale, pastTheLimit, otherAgent, recent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(dirty));
        await StartSummarizedRunAsync(index, StartSummary(otherAgent, agent: "other"));
        foreach (var (runId, second) in new[] { (stale, 1), (pastTheLimit, 2), (recent, 50) })
        {
            await StartSummarizedRunAsync(index, StartSummary(runId));
            Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId), 1, DueBeforeEveryWrite, T0.AddSeconds(second)));
        }
        var before = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId);
        var claimedAt = T0.AddMinutes(1);

        var claimed = await summaries.ClaimDirtyRunSummariesAsync(
            new() { Agents = ["triage"], RefreshedBefore = T0.AddSeconds(30), StaleBefore = T0.AddSeconds(30), Limit = 2 }, claimedAt);

        Assert.Equal([new DirtyRunSummary(dirty, "triage", 1, WalkFrom: null), new DirtyRunSummary(stale, "triage", 1, WalkFrom: null)], claimed);
        var after = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId);
        Assert.Equal((claimedAt, claimedAt), (after[dirty].RefreshedAt, after[stale].RefreshedAt));
        foreach (var runId in new[] { pastTheLimit, otherAgent, recent })
        {
            Assert.Equal(before[runId], after[runId]);
        }
    }

    /// <summary>
    /// Certifies that a claim changes only the refresh time of the rows it returns, and the stale instant of a stale
    /// row: their values stay as they were, a claimed dirty row stays dirty at its dirty version, a claimed stale row
    /// stays clean at its clean version, and a write at the version the claim returned is accepted and cleans the row.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AClaim_LeavesTheValuesAndVersionsOfItsRows()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (dirty, stale) = (Guid.NewGuid(), Guid.NewGuid());
        var dirtyValues = StartSummary(dirty) with { ParentRunId = Guid.NewGuid(), Status = 2, WaitReason = 3, WaitingSince = T0, Attention = true };
        await StartSummarizedRunAsync(index, dirtyValues);
        await summaries.MarkRunsDirtyAsync([dirty]);
        await StartSummarizedRunAsync(index, StartSummary(stale));
        var staleValues = StartSummary(stale) with { Status = 4, FailureReason = "boom", NodeExecutions = 7 };
        Assert.True(await WriteOneSummaryAsync(summaries, staleValues, 1, DueBeforeEveryWrite, T0.AddSeconds(1)));
        Task<IReadOnlyList<DirtyRunSummary>> ClaimAsync(DateTimeOffset refreshedBefore, DateTimeOffset staleBefore, DateTimeOffset now)
            => summaries.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = refreshedBefore, StaleBefore = staleBefore }, now).AsTask();

        Assert.Equal(
            [new DirtyRunSummary(dirty, "triage", 2, WalkFrom: null), new DirtyRunSummary(stale, "triage", 1, WalkFrom: null)],
            await ClaimAsync(T0.AddSeconds(30), T0.AddSeconds(30), T0.AddMinutes(1)));

        var values = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId, row => row.Summary);
        Assert.Equal((dirtyValues, staleValues), (values[dirty], values[stale]));
        Assert.Equal([new DirtyRunSummary(dirty, "triage", 2, WalkFrom: null)], await ClaimAsync(DateTimeOffset.MaxValue, DateTimeOffset.MinValue, T0.AddMinutes(2)));
        Assert.Equal([new DirtyRunSummary(stale, "triage", 1, WalkFrom: null)], await ClaimAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, T0.AddMinutes(2)));
        Assert.True(await WriteOneSummaryAsync(summaries, dirtyValues with { Status = 1 }, 2, DueBeforeEveryWrite, T0.AddMinutes(3)));
        Assert.Empty(await ClaimAsync(DateTimeOffset.MaxValue, DateTimeOffset.MinValue, T0.AddMinutes(4)));
    }

    /// <summary>
    /// Certifies that a second claim skips the rows of the first while its <see cref="DirtyRunSummaryQuery.RefreshedBefore"/>
    /// and <see cref="DirtyRunSummaryQuery.StaleBefore"/> are at or before the first claim's instant, as a refresher
    /// on another host asks a moment later: it takes the other rows that need a refresh, a third claim then takes
    /// none, and once <see cref="DirtyRunSummaryQuery.RefreshedBefore"/> passes the first claim's instant, a claim
    /// takes the first claim's dirty rows again at their versions, because no write cleaned them.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ASecondClaim_SkipsTheRowsOfTheFirst_UntilItsRefreshTimePasses()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var dirty = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToHashSet();
        var stale = Enumerable.Range(0, 2).Select(_ => Guid.NewGuid()).ToHashSet();
        foreach (var runId in dirty.Concat(stale))
        {
            await StartSummarizedRunAsync(index, StartSummary(runId));
        }
        foreach (var runId in stale)
        {
            Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId), 1, DueBeforeEveryWrite, T0));
        }
        var first = T0.AddMinutes(10);
        async Task<IReadOnlyList<DirtyRunSummary>> ClaimAtAsync(DateTimeOffset now, int limit = 100)
            => await summaries.ClaimDirtyRunSummariesAsync(
                new() { RefreshedBefore = now - TimeSpan.FromSeconds(3), StaleBefore = now - TimeSpan.FromMinutes(5), Limit = limit }, now);

        var firstClaim = await ClaimAtAsync(first, limit: 3);
        var secondClaim = await ClaimAtAsync(first.AddSeconds(1));
        var thirdClaim = await ClaimAtAsync(first.AddSeconds(2));
        var afterTheCap = await ClaimAtAsync(first.AddSeconds(3).AddTicks(1));

        var firstIds = firstClaim.Select(row => row.RunId).ToHashSet();
        Assert.True(firstClaim.Count == 3 && firstIds.IsSubsetOf(dirty), "The first claim did not take 3 dirty rows.");
        Assert.True(
            dirty.Concat(stale).Except(firstIds).ToHashSet().SetEquals(secondClaim.Select(row => row.RunId)),
            "The second claim did not take exactly the rows the first one left.");
        Assert.Empty(thirdClaim);
        Assert.Equal(firstClaim.OrderBy(row => row.RunId), afterTheCap.OrderBy(row => row.RunId));
    }

    /// <summary>
    /// Certifies that claims from several callers at once each succeed, return disjoint rows, and together return
    /// every row that needs a refresh and no other: each caller claims small pages until a claim returns none.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ConcurrentClaims_ReturnDisjointRows_AndTogetherEveryRowThatNeedsARefresh()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        const int dirtyRuns = 48, staleRuns = 16, callers = 8, limit = 5;
        var due = new HashSet<Guid>();
        for (var i = 0; i < dirtyRuns + staleRuns; i++)
        {
            var runId = Guid.NewGuid();
            await StartSummarizedRunAsync(index, StartSummary(runId));
            if (i >= dirtyRuns)
            {
                Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId), 1, DueBeforeEveryWrite, T0));
            }
            due.Add(runId);
        }
        var (recent, ended) = (Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(recent), now: T0.AddHours(1));
        await StartSummarizedRunAsync(index, StartSummary(ended));
        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(ended) with { EndedAt = T0 }, 1, DueBeforeEveryWrite, T0));
        var now = T0.AddMinutes(10);
        DirtyRunSummaryQuery query = new() { RefreshedBefore = now.AddSeconds(-3), StaleBefore = now.AddMinutes(-5), Limit = limit };

        var claims = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
        {
            var mine = new List<DirtyRunSummary>();
            for (var round = 0; round < due.Count; round++)
            {
                IReadOnlyList<DirtyRunSummary> page;
                try
                {
                    page = await summaries.ClaimDirtyRunSummariesAsync(query, now);
                }
                catch (Exception exception)
                {
                    Assert.Fail($"A claim that ran beside {callers - 1} others threw {exception.GetType().Name}: {exception.Message}");
                    throw;
                }
                if (page.Count == 0)
                {
                    break;
                }
                mine.AddRange(page);
            }
            return mine;
        })));

        var claimed = claims.SelectMany(rows => rows).Select(row => row.RunId).ToList();
        Assert.True(claimed.Count == claimed.Distinct().Count(), $"{claimed.Count - claimed.Distinct().Count()} rows went to more than one claim.");
        Assert.True(due.SetEquals(claimed), "The claims together did not return exactly the rows that need a refresh.");
    }

    /// <summary>
    /// Certifies that the list pages through 1,000 runs, half of them with one start time, newest first: the walk
    /// returns every run once, the start times never rise, a page never holds its cursor row, every page before the
    /// last is full, a page after any row starts at the row that followed it in the walk, and the page after the last
    /// row is empty. Within one start time the order is the store's own total order on the run id.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_TheListPagesAThousandRunsNewestFirst_WithNoDuplicateAndNoGap()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var started = new HashSet<Guid>();
        for (var i = 0; i < 1_000; i++)
        {
            var runId = Guid.NewGuid();
            await StartSummarizedRunAsync(index, StartSummary(runId, startedAt: i % 2 == 0 ? T0 : T0.AddSeconds(1 + i % 25)));
            started.Add(runId);
        }
        const int pageSize = 37;

        var found = new List<RunSummaryRow>();
        var pages = new List<int>();
        RunSummaryCursor? after = null;
        while (await summaries.ListRunSummariesAsync(new() { After = after, Limit = pageSize }) is { Count: > 0 } page)
        {
            Assert.True(page.Count <= pageSize, $"A page holds {page.Count} rows, more than the limit {pageSize}.");
            Assert.True(after is null || page.All(row => row.Summary.RunId != after.Value.RunId), $"The page after {after} holds its cursor row.");
            found.AddRange(page);
            pages.Add(page.Count);
            Assert.True(found.Count <= started.Count, $"The walk returned {found.Count} rows for {started.Count} runs.");
            after = CursorOf(page[^1]);
        }
        var ids = found.Select(row => row.Summary.RunId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.True(started.SetEquals(ids), "The walk did not return exactly the started runs.");
        Assert.All(pages.SkipLast(1), count => Assert.Equal(pageSize, count));
        for (var i = 1; i < found.Count; i++)
        {
            Assert.True(found[i].Summary.StartedAt <= found[i - 1].Summary.StartedAt, $"Row {i} of the walk started after row {i - 1}.");
        }

        Assert.Equal([ids[500]], (await summaries.ListRunSummariesAsync(new() { After = CursorOf(found[499]), Limit = 1 })).Select(row => row.Summary.RunId));
        Assert.Equal([ids[750]], (await summaries.ListRunSummariesAsync(new() { After = CursorOf(found[749]), Limit = 1 })).Select(row => row.Summary.RunId));
        Assert.Empty(await summaries.ListRunSummariesAsync(new() { After = CursorOf(found[^1]), Limit = pageSize }));
    }

    /// <summary>
    /// Certifies that every filter of the list and the count matches exactly: the agent ordinally and
    /// case-sensitively with no trimming, the status, the wait reason, attention, the parent run, one attribute, and
    /// two attributes that must both be rows of the run, and the values together. The count of each filter equals the
    /// number of rows its list returns, and its grouped count holds one group for each set of status, wait reason, and
    /// attention of those rows, with the number of rows that hold it.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_EveryFilter_MatchesExactly()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var parent = Guid.NewGuid();
        var (a1, a2, a3, a4) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(a1, "triage") with { Status = 1 }, attributes: [new("tenant", "acme"), new("region", "eu")]);
        await StartSummarizedRunAsync(
            index, StartSummary(a2, "Triage") with { Status = 2, WaitReason = 3, Attention = true, ParentRunId = parent }, attributes: [new("tenant", "acme")]);
        await StartSummarizedRunAsync(
            index, StartSummary(a3, "triage") with { Status = 2, WaitReason = 4, Attention = true, ParentRunId = parent },
            attributes: [new("tenant", "Acme"), new("region", "eu")]);
        await StartSummarizedRunAsync(
            index, StartSummary(a4, "triage ") with { Status = 3, ParentRunId = Guid.NewGuid() }, attributes: [new("tenant", "globex")]);
        (RunSummaryFilter Filter, Guid[] Expected)[] cases =
        [
            (new(), [a1, a2, a3, a4]),
            (new() { Agent = "triage" }, [a1, a3]),
            (new() { Agent = "Triage" }, [a2]),
            (new() { Agent = "triage " }, [a4]),
            (new() { Agent = "TRIAGE" }, []),
            (new() { Status = 2 }, [a2, a3]),
            (new() { Status = 0 }, []),
            (new() { WaitReason = 3 }, [a2]),
            (new() { WaitReason = 4 }, [a3]),
            (new() { Attention = true }, [a2, a3]),
            (new() { ParentRunId = parent }, [a2, a3]),
            (new() { Attributes = [new("tenant", "acme")] }, [a1, a2]),
            (new() { Attributes = [new("tenant", "Acme")] }, [a3]),
            (new() { Attributes = [new("tenant", "ACME")] }, []),
            (new() { Attributes = [new("region", "eu")] }, [a1, a3]),
            (new() { Attributes = [new("tenant", "acme"), new("region", "eu")] }, [a1]),
            (new() { Attributes = [new("tenant", "globex"), new("region", "eu")] }, []),
            (new() { Attributes = [new(RunAttribute.RunKey, a4.ToString("D"))] }, [a4]),
            (new() { Agent = "triage", Status = 2, Attention = true }, [a3]),
            (new() { Agent = "triage", Attributes = [new("region", "eu")] }, [a1, a3]),
            (new() { ParentRunId = parent, WaitReason = 3, Attributes = [new("tenant", "acme")] }, [a2]),
        ];

        var rows = (await AllRunSummariesAsync(store, summaries)).ToDictionary(row => row.Summary.RunId, row => row.Summary);
        foreach (var (filter, expected) in cases)
        {
            var listed = await RunIdsAsync(store, summaries, filter);
            Assert.True(listed.SetEquals(expected), $"The filter {Describe(filter)} listed {listed.Count} runs, not exactly the {expected.Length} it matches.");
            Assert.Equal(expected.Length, await summaries.CountRunSummariesAsync(filter, 100));
            Assert.Equal(
                Groups(expected.Select(id => rows[id])),
                Ordered(await summaries.CountRunSummaryGroupsAsync(filter, 100)));
        }

        static string Describe(RunSummaryFilter filter)
            => $"(agent {filter.Agent ?? "any"}, status {filter.Status?.ToString() ?? "any"}, wait reason {filter.WaitReason?.ToString() ?? "any"}, "
            + $"attention {filter.Attention}, parent {filter.ParentRunId?.ToString() ?? "any"}, "
            + $"attributes [{string.Join(", ", filter.Attributes.Select(a => $"{a.Key}={a.Value}"))}])";
    }

    /// <summary>
    /// Certifies that an attribute filter matches the run index rows of the row's current segment only, in the list,
    /// the count, and the grouped count alike: before a write moves the row to a later segment, the later segment's
    /// rows do not match it; after, they do, and the first segment's rows no longer do. Another run's row with the
    /// same rows matches throughout.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AnAttributeFilter_MatchesTheRowsCurrentSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, segment, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await StartSummarizedRunAsync(index, StartSummary(runId), attributes: [new("tenant", "first")]);
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(segment, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(75), BlobContent(4), [RunRow(runId), new("tenant", "second")]));
        await StartSummarizedRunAsync(index, StartSummary(other), attributes: [new("tenant", "second")]);
        RunSummaryFilter first = new() { Attributes = [new("tenant", "first")] };
        RunSummaryFilter second = new() { Attributes = [new("tenant", "second")] };

        RunSummaryGroupCount Started(long count) => new(Status: 0, WaitReason: null, Attention: false, count);

        Assert.Equal([runId], await RunIdsAsync(store, summaries, first));
        Assert.Equal([other], await RunIdsAsync(store, summaries, second));
        Assert.Equal(1, await summaries.CountRunSummariesAsync(second, 10));
        Assert.Equal([Started(1)], await summaries.CountRunSummaryGroupsAsync(second, 10));

        Assert.True(await WriteOneSummaryAsync(summaries, StartSummary(runId) with { Segment = segment }, 1, DueBeforeEveryWrite, T0.AddMinutes(1)));

        Assert.Empty(await RunIdsAsync(store, summaries, first));
        Assert.Equal(0, await summaries.CountRunSummariesAsync(first, 10));
        Assert.Empty(await summaries.CountRunSummaryGroupsAsync(first, 10));
        Assert.True(new HashSet<Guid> { runId, other }.SetEquals(await RunIdsAsync(store, summaries, second)));
        Assert.Equal(2, await summaries.CountRunSummariesAsync(second, 10));
        Assert.Equal([Started(2)], await summaries.CountRunSummaryGroupsAsync(second, 10));
        Assert.Equal(segment, Assert.Single(await AllRunSummariesAsync(store, summaries), row => row.Summary.RunId == runId).Summary.Segment);
    }

    /// <summary>
    /// Starts four runs whose first segment holds <paramref name="attribute"/>, then moves each row with a write to a
    /// later segment that does not, so a filter on the attribute matches none of them. Two run ids sort before and two
    /// after every random one, in each byte order a store may keep a <see cref="Guid"/> in, and the runs start before
    /// the caller's, so a store that takes the attribute's index rows up to the limit before it checks each row's
    /// current segment takes some of them and counts fewer rows than the limit.
    /// </summary>
    private static async Task StartRunsMovedOffAsync(
        IRunIndexStore index, IAgentRunSummaryStore summaries, RunAttribute attribute, Guid? parentRunId = null)
    {
        foreach (var edge in new byte[] { 0x00, 0xFF, 0x00, 0xFF })
        {
            var bytes = new byte[16];
            Array.Fill(bytes, edge);
            Random.Shared.NextBytes(bytes.AsSpan(6, 4));
            var (runId, segment) = (new Guid(bytes), Guid.NewGuid());
            var moved = StartSummary(runId) with { Status = 5, ParentRunId = parentRunId };
            await StartSummarizedRunAsync(index, moved, attributes: [attribute]);
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(segment, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(77), BlobContent(4), [RunRow(runId)]));
            Assert.True(await WriteOneSummaryAsync(summaries, moved with { Segment = segment }, 1, DueBeforeEveryWrite, T0.AddMinutes(1)));
        }
    }

    /// <summary>
    /// Certifies that the count stops at its limit: it returns the number of matching rows when that is less than the
    /// limit, else the limit, for every row and for a filter, up to a limit of <see cref="long.MaxValue"/>. With an
    /// attribute filter the limit counts matching rows, not the attribute's index rows: rows whose earlier segment
    /// holds the attribute do not match, and a limit below the number of matching rows still returns the limit.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_TheCount_StopsAtItsLimit()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        for (var i = 0; i < 7; i++)
        {
            await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid(), agent: i < 5 ? "a" : "b"));
        }

        Assert.Equal(1, await summaries.CountRunSummariesAsync(new(), 1));
        Assert.Equal(3, await summaries.CountRunSummariesAsync(new(), 3));
        Assert.Equal(7, await summaries.CountRunSummariesAsync(new(), 7));
        Assert.Equal(7, await summaries.CountRunSummariesAsync(new(), 8));
        Assert.Equal(7, await summaries.CountRunSummariesAsync(new(), long.MaxValue));
        Assert.Equal(1, await summaries.CountRunSummariesAsync(new() { Agent = "b" }, 1));
        Assert.Equal(2, await summaries.CountRunSummariesAsync(new() { Agent = "b" }, 5));
        Assert.Equal(4, await summaries.CountRunSummariesAsync(new() { Agent = "a" }, 4));
        Assert.Equal(0, await summaries.CountRunSummariesAsync(new() { Agent = "c" }, 5));

        RunAttribute tenant = new("tenant", "counted");
        await StartRunsMovedOffAsync(index, summaries, tenant);
        for (var i = 0; i < 5; i++)
        {
            await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()), attributes: [tenant]);
        }
        RunSummaryFilter byTenant = new() { Attributes = [tenant] };
        foreach (var limit in new long[] { 1, 3, 4, 5 })
        {
            Assert.Equal(limit, await summaries.CountRunSummariesAsync(byTenant, limit));
        }
        Assert.Equal(5, await summaries.CountRunSummariesAsync(byTenant, 6));
        Assert.Equal(5, await summaries.CountRunSummariesAsync(byTenant, long.MaxValue));
    }

    /// <summary>
    /// Certifies that the grouped count holds one group for each set of status, wait reason, and attention that a
    /// matching row holds: rows that differ only in their wait reason, a wait reason of none included, or only in
    /// attention fall in groups of their own. It reads at most its limit of matching rows: with a limit below the
    /// number of matching rows, its groups add up to the limit and none counts more rows than hold its values; with a
    /// limit at or above that number, the groups are exact, up to a limit of <see cref="long.MaxValue"/>. No matching
    /// row gives no group. With an attribute filter the limit counts matching rows, not the attribute's index rows:
    /// rows whose earlier segment holds the attribute fall in no group, and a limit below the number of matching rows
    /// still gives groups that add up to the limit.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_TheGroupedCount_CountsEachSetOfValues_AndReadsAtMostItsLimit()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        RunSummaryValues[] started =
        [
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 3, Attention = true },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 3, Attention = true },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 4, Attention = true },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 4 },
            StartSummary(Guid.NewGuid()) with { Status = 1 },
            StartSummary(Guid.NewGuid(), agent: "other") with { Status = 3, Attention = true },
        ];
        foreach (var summary in started)
        {
            await StartSummarizedRunAsync(index, summary);
        }
        var every = Groups(started);

        Assert.Equal(6, every.Count);
        Assert.Equal(every, Ordered(await summaries.CountRunSummaryGroupsAsync(new(), started.Length)));
        Assert.Equal(every, Ordered(await summaries.CountRunSummaryGroupsAsync(new(), long.MaxValue)));
        Assert.Equal(Groups(started[..^1]), Ordered(await summaries.CountRunSummaryGroupsAsync(new() { Agent = "triage" }, 100)));
        Assert.Empty(await summaries.CountRunSummaryGroupsAsync(new() { Agent = "none" }, 100));
        async Task AssertCutAsync(RunSummaryFilter filter, long limit, List<RunSummaryGroupCount> exact)
        {
            var cut = await summaries.CountRunSummaryGroupsAsync(filter, limit);
            Assert.Equal(limit, cut.Sum(group => group.Count));
            Assert.All(cut, group => Assert.InRange(group.Count, 1, exact.FirstOrDefault(g => Key(g) == Key(group)).Count));
        }
        foreach (var limit in new long[] { 1, 4, started.Length - 1 })
        {
            await AssertCutAsync(new(), limit, every);
        }
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.CountRunSummaryGroupsAsync(new(), 0));

        RunAttribute tenant = new("tenant", "grouped");
        await StartRunsMovedOffAsync(index, summaries, tenant);
        RunSummaryValues[] matching =
        [
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 0 },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 3, Attention = true },
            StartSummary(Guid.NewGuid()) with { Status = 1, WaitReason = 3, Attention = true },
        ];
        foreach (var summary in matching)
        {
            await StartSummarizedRunAsync(index, summary, attributes: [tenant]);
        }
        RunSummaryFilter byTenant = new() { Attributes = [tenant] };
        var exact = Groups(matching);
        foreach (var limit in new long[] { 1, 3, 4 })
        {
            await AssertCutAsync(byTenant, limit, exact);
        }
        Assert.Equal(exact, Ordered(await summaries.CountRunSummaryGroupsAsync(byTenant, matching.Length)));
        Assert.Equal(exact, Ordered(await summaries.CountRunSummaryGroupsAsync(byTenant, long.MaxValue)));

        static (int, int?, bool) Key(RunSummaryGroupCount group) => (group.Status, group.WaitReason, group.Attention);
    }

    /// <summary>
    /// Certifies that a parent run filter together with an attribute filter matches exactly the parent's children whose
    /// current segment holds every attribute, in the list, the count, and the grouped count alike. A child in another
    /// tenant, a child whose first segment holds the attribute but whose current segment does not, a run of the tenant
    /// with no parent, and a run of the tenant with another parent do not match; a child whose current segment holds
    /// the attribute and whose first segment does not matches. The count and the grouped count read at most their limit
    /// of matching rows: with a limit below the number of matching rows, the count returns the limit and the groups add
    /// up to it; with a limit at or above that number, up to <see cref="long.MaxValue"/>, both are exact.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AParentAndAttributeFilter_MatchesTheChildrenWhoseCurrentSegmentHoldsTheAttribute()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var parent = Guid.NewGuid();
        RunAttribute tenant = new("tenant", "children");
        RunAttribute elsewhere = new("tenant", "elsewhere");
        await StartRunsMovedOffAsync(index, summaries, tenant, parent);
        RunSummaryValues[] children =
        [
            StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 0 },
            StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 0 },
            StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 0 },
            StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 1, WaitReason = 3, Attention = true },
            StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 1, WaitReason = 3, Attention = true },
        ];
        foreach (var child in children)
        {
            await StartSummarizedRunAsync(index, child, attributes: [tenant]);
        }
        var movedOn = StartSummary(Guid.NewGuid()) with { ParentRunId = parent, Status = 2 };
        await StartSummarizedRunAsync(index, movedOn, attributes: [elsewhere]);
        var segment = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(segment, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(78), BlobContent(4), [RunRow(movedOn.RunId), tenant]));
        movedOn = movedOn with { Segment = segment };
        Assert.True(await WriteOneSummaryAsync(summaries, movedOn, 1, DueBeforeEveryWrite, T0.AddMinutes(1)));
        await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()) with { ParentRunId = parent }, attributes: [elsewhere]);
        await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()), attributes: [tenant]);
        await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()) with { ParentRunId = Guid.NewGuid() }, attributes: [tenant]);
        RunSummaryValues[] matching = [.. children, movedOn];
        RunSummaryFilter filter = new() { ParentRunId = parent, Attributes = [tenant] };
        var exact = Groups(matching);

        var listed = await RunIdsAsync(store, summaries, filter);
        Assert.True(
            listed.SetEquals(matching.Select(row => row.RunId)),
            $"The parent and attribute filter listed {listed.Count} runs, not exactly the {matching.Length} children it matches.");
        foreach (var limit in new long[] { 1, 3, matching.Length - 1 })
        {
            Assert.Equal(limit, await summaries.CountRunSummariesAsync(filter, limit));
            var cut = await summaries.CountRunSummaryGroupsAsync(filter, limit);
            Assert.Equal(limit, cut.Sum(group => group.Count));
            Assert.All(cut, group => Assert.InRange(group.Count, 1, exact.FirstOrDefault(g => Key(g) == Key(group)).Count));
        }
        foreach (var limit in new long[] { matching.Length, matching.Length + 1, long.MaxValue })
        {
            Assert.Equal(matching.Length, await summaries.CountRunSummariesAsync(filter, limit));
            Assert.Equal(exact, Ordered(await summaries.CountRunSummaryGroupsAsync(filter, limit)));
        }

        static (int, int?, bool) Key(RunSummaryGroupCount group) => (group.Status, group.WaitReason, group.Attention);
    }

    private static List<RunSummaryGroupCount> Groups(IEnumerable<RunSummaryValues> rows)
        => Ordered(rows.GroupBy(row => (row.Status, row.WaitReason, row.Attention))
            .Select(group => new RunSummaryGroupCount(group.Key.Status, group.Key.WaitReason, group.Key.Attention, group.LongCount())));

    private static List<RunSummaryGroupCount> Ordered(IEnumerable<RunSummaryGroupCount> groups)
        => [.. groups.OrderBy(group => group.Status).ThenBy(group => group.WaitReason ?? -1).ThenBy(group => group.Attention)];

    /// <summary>
    /// Certifies that a limit below 1, 0 or a negative one, is rejected with an
    /// <see cref="ArgumentOutOfRangeException"/> by the list, the claim, the count, and the grouped count, and that a
    /// list or claim limit above <see cref="StoreBounds.MaxMonitorPageSize"/> is clamped down to it.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ALimitBelowOne_IsRejected_AndOneAboveTheCap_IsClamped()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var max = store.Bounds.MaxMonitorPageSize;
        for (var i = 0; i <= max; i++)
        {
            await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()));
        }
        DirtyRunSummaryQuery Dirty(int limit) => new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = T0, Limit = limit };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ListRunSummariesAsync(new() { Limit = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ListRunSummariesAsync(new() { Limit = -1 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ClaimDirtyRunSummariesAsync(Dirty(0), T0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.ClaimDirtyRunSummariesAsync(Dirty(-1), T0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.CountRunSummariesAsync(new(), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.CountRunSummariesAsync(new(), -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.CountRunSummaryGroupsAsync(new(), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await summaries.CountRunSummaryGroupsAsync(new(), -1));

        Assert.Equal(max, (await summaries.ListRunSummariesAsync(new() { Limit = max + 1 })).Count);
        Assert.Equal(max, (await summaries.ListRunSummariesAsync(new() { Limit = int.MaxValue })).Count);
        Assert.Equal(max, (await summaries.ClaimDirtyRunSummariesAsync(Dirty(max + 1), T0)).Count);
        Assert.Equal(max, (await summaries.ClaimDirtyRunSummariesAsync(Dirty(int.MaxValue), T0)).Count);
    }

    /// <summary>
    /// Certifies that the list and the claim reject a null query, and the count and the grouped count a null filter,
    /// each with an <see cref="ArgumentNullException"/>, also when the store holds a row that every filter matches.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_ANullQueryOrFilter_IsRejected()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        await StartSummarizedRunAsync(index, StartSummary(Guid.NewGuid()));

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.ListRunSummariesAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.ClaimDirtyRunSummariesAsync(null!, T0));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.CountRunSummariesAsync(null!, 10));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.CountRunSummaryGroupsAsync(null!, 10));
    }

    /// <summary>
    /// Certifies that a run's row lives as long as its last segment: the retention sweep keeps it while a workflow
    /// with the run's <c>$run</c> row remains, deletes it with the last one, also when one sweep deletes every segment
    /// of the run, and leaves another run's row alone. A workflow whose <c>$run</c> value is the run id in upper case
    /// is no segment of the run: the sweep that deletes it leaves the run's row.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_TheRowIsDeletedWithTheRunsLastSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, segment, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var queue = $"summary-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember(queue: queue)]), T0, BlobAddress(76), BlobContent(4), [RunRow(runId)], summary: StartSummary(runId)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(segment, [WorkflowMember(queue: queue, dueTime: T0.AddMinutes(1))]), T0, BlobAddress(76), BlobContent(4), [RunRow(runId)]));
        await StartSummarizedRunAsync(index, StartSummary(other));
        var upperQueue = $"summary-upper-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [WorkflowMember(queue: upperQueue)]), T0, BlobAddress(76), BlobContent(4),
            [new(RunAttribute.RunKey, other.ToString("D").ToUpperInvariant())]));
        async Task SucceedAsync(DateTimeOffset now, string? on = null)
        {
            var claimed = Assert.Single(await ClaimAsync(store, now, queue: on ?? queue));
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), now);
        }

        await SucceedAsync(T0);
        await SucceedAsync(T0, upperQueue);
        Assert.Equal(2, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));
        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.True(
            new HashSet<Guid> { runId, other }.SetEquals(await RunIdsAsync(store, summaries)),
            "Purging the run's first segment deleted its summary row while a later segment remains.");

        await SucceedAsync(T0.AddMinutes(1));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));
        Assert.Equal([other], await RunIdsAsync(store, summaries));
        Assert.Equal(1, await summaries.CountRunSummariesAsync(new(), 10));

        var (once, onceSegment) = (Guid.NewGuid(), Guid.NewGuid());
        var onceQueue = $"summary-{once:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(once, [WorkflowMember(queue: onceQueue)]), T0, BlobAddress(76), BlobContent(4), [RunRow(once)], summary: StartSummary(once)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(onceSegment, [WorkflowMember(queue: onceQueue, dueTime: T0.AddMinutes(1))]), T0, BlobAddress(76), BlobContent(4), [RunRow(once)]));
        await SucceedAsync(T0, onceQueue);
        await SucceedAsync(T0.AddMinutes(1), onceQueue);
        Assert.Equal(2, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));
        Assert.True(
            new HashSet<Guid> { other }.SetEquals(await RunIdsAsync(store, summaries)),
            "A sweep that deleted both segments of a run kept its summary row.");
    }

    /// <summary>
    /// Certifies that a start whose run id already has a row replaces that row: after the retention sweep deletes the
    /// run's first workflow and keeps its row for a later segment, and a write gives that row a walk start, a new start
    /// of that id writes the row dirty at dirty version 1 and clean version 0 with the start values, the start instant
    /// as its refresh time, and no walk start.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AStartOverALeftoverRow_ReplacesIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, segment) = (Guid.NewGuid(), Guid.NewGuid());
        var queue = $"summary-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember(queue: queue)]), T0, BlobAddress(78), BlobContent(4), [RunRow(runId)], summary: StartSummary(runId)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(segment, [WorkflowMember(queue: queue, dueTime: T0.AddMinutes(1))]), T0, BlobAddress(78), BlobContent(4), [RunRow(runId)]));
        var claimed = Assert.Single(await ClaimAsync(store, T0, queue: queue));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));
        await summaries.MarkRunsDirtyAsync([runId]);
        Assert.True(await WriteOneSummaryAsync(
            summaries, StartSummary(runId) with { Status = 2, NodeExecutions = 4 }, 2, DueBeforeEveryWrite, T0.AddHours(1), walkFrom: Guid.NewGuid()));
        var again = StartSummary(runId, agent: "again", startedAt: T0.AddHours(2));

        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember(dueTime: T0.AddDays(1))]), T0.AddHours(2), BlobAddress(78), BlobContent(4), [RunRow(runId)], summary: again));

        var row = Assert.Single(await AllRunSummariesAsync(store, summaries));
        Assert.Equal((again, T0.AddHours(2)), (row.Summary, row.RefreshedAt));
        Assert.Equal([new DirtyRunSummary(runId, "again", 1, WalkFrom: null)], await ClaimDirtyRowsAsync(store, summaries, T0.AddHours(3)));
        Assert.True(await WriteOneSummaryAsync(summaries, again with { Status = 1 }, 1, DueBeforeEveryWrite, T0.AddHours(3)));
        Assert.Empty(await ClaimDirtyRowsAsync(store, summaries, T0.AddHours(3)));
    }
}
