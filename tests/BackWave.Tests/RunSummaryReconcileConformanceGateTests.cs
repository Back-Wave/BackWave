using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the run summary reconcile clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes from the
/// planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class RunSummaryReconcileConformanceGateTests
{
    public enum Fault
    {
        None,
        KeepsTheRowOfARunNoWorkflowIndexes,
        ChecksOnlyTheRunsOwnWorkflow,
        AddsNoRow,
        AddsTheRowClean,
        AddsTheRowRefreshedNow,
        MarksEveryRowAgain,
        IgnoresTheLimit,
        SharesTheLimitBetweenTheHalves,
        AcceptsALimitOfZero,
        FailsBesideAnotherReconcile,
        AWriteKeepsTheStartTimeOfAnAddedRow,
        MarksNoRow,
        MarksARowRefreshedAfterItsMemberEnded,
        MarksARowWithAnEndTime,
        MarksByTheRunsFirstWorkflow,
        IgnoresTheCutoff,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["orphan"] = s => s.Clause_5_22_RunSummary_AReconcile_DeletesTheRowOfARunNoWorkflowIndexes(),
        ["missing row"] = s => s.Clause_5_22_RunSummary_AReconcile_AddsADirtyRowForAnIndexedRunWithNone(),
        ["indexed run"] = s => s.Clause_5_22_RunSummary_AReconcile_LeavesTheRowOfAnIndexedRunAsItIs(),
        ["limit"] = s => s.Clause_5_22_RunSummary_AReconcile_DeletesAtMostTheLimit_AndAddsAtMostTheLimit(),
        ["limit below one"] = s => s.Clause_5_22_RunSummary_AReconcileLimitBelowOne_IsRejected(),
        ["concurrent"] = s => s.Clause_5_22_RunSummary_ConcurrentReconciles_EachChangeARowOnce_AndNoneFails(),
        ["changed run"] = s => s.Clause_5_22_RunSummary_AReconcile_MarksALiveRowWhoseSegmentChangedAfterItsRefresh(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.KeepsTheRowOfARunNoWorkflowIndexes, "orphan" },
        { Fault.ChecksOnlyTheRunsOwnWorkflow, "orphan" },
        { Fault.AddsNoRow, "missing row" },
        { Fault.AddsTheRowClean, "missing row" },
        { Fault.AddsTheRowRefreshedNow, "missing row" },
        { Fault.AWriteKeepsTheStartTimeOfAnAddedRow, "missing row" },
        { Fault.MarksEveryRowAgain, "indexed run" },
        { Fault.IgnoresTheLimit, "limit" },
        { Fault.SharesTheLimitBetweenTheHalves, "limit" },
        { Fault.AcceptsALimitOfZero, "limit below one" },
        { Fault.FailsBesideAnotherReconcile, "concurrent" },
        { Fault.MarksNoRow, "changed run" },
        { Fault.MarksARowRefreshedAfterItsMemberEnded, "changed run" },
        { Fault.MarksARowWithAnEndTime, "changed run" },
        { Fault.MarksByTheRunsFirstWorkflow, "changed run" },
        { Fault.MarksEveryRowAgain, "changed run" },
        { Fault.IgnoresTheLimit, "changed run" },
        { Fault.IgnoresTheCutoff, "changed run" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
    {
        var suite = new PlantedSuite(fault);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](suite));
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task TheUnfaultedStore_PassesEveryClause(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new PlantedSuite(Fault.None, output));

        Assert.Empty(output.Lines);
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreWithoutTheCapability_SkipsEveryClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new WithoutRunSummary(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: RunSummary not declared", line);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null) : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.RunSummary;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedReconcileStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    private sealed class WithoutRunSummary(ITestOutputHelper output) : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.None;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    private sealed class PlantedReconcileStore(InMemoryJobStore memory, Fault fault)
        : DelegatingJobStore(memory), IRunIndexStore, IStateBlobStore, IAgentRunSummaryStore
    {
        private readonly HashSet<Guid> _hidden = [];
        private readonly HashSet<Guid> _unmarked = [];
        private readonly Dictionary<Guid, RunSummaryRow> _kept = [];
        private readonly Dictionary<Guid, DateTimeOffset> _addedStarts = [];
        private readonly TaskCompletionSource _secondReconcile = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;

        public async ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
            int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.IgnoresTheLimit:
                    return await memory.ReconcileRunSummariesAsync(int.MaxValue, endedBefore, cancellationToken);
                case Fault.AcceptsALimitOfZero:
                    return await memory.ReconcileRunSummariesAsync(Math.Max(limit, 1), endedBefore, cancellationToken);
                case Fault.IgnoresTheCutoff:
                    return await memory.ReconcileRunSummariesAsync(limit, DateTimeOffset.MaxValue, cancellationToken);
                case Fault.FailsBesideAnotherReconcile:
                    if (Interlocked.Increment(ref _inFlight) > 1)
                    {
                        Interlocked.Decrement(ref _inFlight);
                        _secondReconcile.TrySetResult();
                        throw new InvalidOperationException("Another reconcile added a row first, and this one failed on it.");
                    }
                    try
                    {
                        await _secondReconcile.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                        return await memory.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _inFlight);
                    }
            }
            var before = await StoredRowsAsync(cancellationToken);
            var result = await memory.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken);
            var after = await StoredRowsAsync(cancellationToken);
            var added = after.Values.Where(row => !before.ContainsKey(row.Summary.RunId)).ToList();
            switch (fault)
            {
                case Fault.KeepsTheRowOfARunNoWorkflowIndexes:
                    foreach (var row in before.Values.Where(row => !after.ContainsKey(row.Summary.RunId)))
                    {
                        _kept[row.Summary.RunId] = row;
                    }
                    return result with { Deleted = 0 };
                case Fault.ChecksOnlyTheRunsOwnWorkflow:
                    var deleted = result.Deleted;
                    foreach (var runId in after.Keys)
                    {
                        var own = await memory.GetRunAttributesAsync(runId, cancellationToken);
                        if (!own.Contains(new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))) && _hidden.Add(runId))
                        {
                            deleted++;
                        }
                    }
                    return result with { Deleted = deleted };
                case Fault.AddsNoRow:
                    _hidden.UnionWith(added.Select(row => row.Summary.RunId));
                    return result with { Added = 0 };
                case Fault.AddsTheRowClean:
                    foreach (var row in added)
                    {
                        await memory.WriteRunSummariesAsync([new RunSummaryWrite(row.Summary, 1, null, WalkFrom: null)], row.RefreshedAt, cancellationToken);
                    }
                    break;
                case Fault.AddsTheRowRefreshedNow:
                    foreach (var row in added)
                    {
                        await memory.SetAsideRunSummaryAsync(row.Summary.RunId, DateTimeOffset.UtcNow, cancellationToken);
                    }
                    break;
                case Fault.MarksEveryRowAgain:
                    await memory.MarkRunsDirtyAsync(before.Keys, cancellationToken);
                    break;
                case Fault.AWriteKeepsTheStartTimeOfAnAddedRow:
                    foreach (var row in added)
                    {
                        _addedStarts[row.Summary.RunId] = row.Summary.StartedAt;
                    }
                    break;
                case Fault.MarksNoRow:
                    _unmarked.UnionWith(await RowsWithAMemberEndedAfterAsync(before.Values, row => row.Summary.Segment, endedBefore, cancellationToken));
                    return result with { Marked = 0 };
                case Fault.MarksByTheRunsFirstWorkflow:
                    var onlyInALaterSegment = (await RowsWithAMemberEndedAfterAsync(before.Values, row => row.Summary.Segment, endedBefore, cancellationToken))
                        .Except(await RowsWithAMemberEndedAfterAsync(before.Values, row => row.Summary.RunId, endedBefore, cancellationToken)).ToList();
                    _unmarked.UnionWith(onlyInALaterSegment);
                    return result with { Marked = result.Marked - onlyInALaterSegment.Count };
                case Fault.MarksARowRefreshedAfterItsMemberEnded:
                case Fault.MarksARowWithAnEndTime:
                    var extra = new List<Guid>();
                    foreach (var row in before.Values.Where(row => (row.Summary.EndedAt is null) == (fault == Fault.MarksARowRefreshedAfterItsMemberEnded)))
                    {
                        var members = (await memory.GetWorkflowAsync(row.Summary.Segment, cancellationToken))?.Members ?? [];
                        if (members.Any(member => member.TerminalAt is { } ended && ended < endedBefore
                            && (fault == Fault.MarksARowWithAnEndTime ? ended > row.RefreshedAt : ended <= row.RefreshedAt)))
                        {
                            extra.Add(row.Summary.RunId);
                        }
                    }
                    var spare = Math.Min(extra.Count, limit - result.Marked);
                    await memory.MarkRunsDirtyAsync(extra.Take(spare).ToList(), cancellationToken);
                    return result with { Marked = result.Marked + spare };
                case Fault.SharesTheLimitBetweenTheHalves:
                    var room = limit - result.Deleted;
                    _hidden.UnionWith(added.Skip(room).Select(row => row.Summary.RunId));
                    return result with { Added = Math.Min(result.Added, room) };
            }
            return result;
        }

        private async ValueTask<List<Guid>> RowsWithAMemberEndedAfterAsync(
            IEnumerable<RunSummaryRow> rows, Func<RunSummaryRow, Guid> workflowOf, DateTimeOffset endedBefore, CancellationToken cancellationToken)
        {
            var found = new List<Guid>();
            foreach (var row in rows.Where(row => row.Summary.EndedAt is null))
            {
                var members = (await memory.GetWorkflowAsync(workflowOf(row), cancellationToken))?.Members ?? [];
                if (members.Any(member => member.TerminalAt > row.RefreshedAt && member.TerminalAt < endedBefore))
                {
                    found.Add(row.Summary.RunId);
                }
            }
            return found;
        }

        public async ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
        {
            var page = (await memory.ListRunSummariesAsync(query, cancellationToken)).Where(row => !_hidden.Contains(row.Summary.RunId));
            return query.After is null ? [.. _kept.Values, .. page] : [.. page];
        }

        public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
            DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
            => [.. (await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken)).Where(row => !_hidden.Contains(row.RunId) && !_unmarked.Contains(row.RunId))];

        public ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
            IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.WriteRunSummariesAsync(
                [
                    .. writes.Select(write => _addedStarts.TryGetValue(write.Summary.RunId, out var startedAt)
                        ? write with { Summary = write.Summary with { StartedAt = startedAt } }
                        : write),
                ],
                now, cancellationToken);

        public ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => memory.ReadRunMembersAsync(runIds, cancellationToken);

        public ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
            => memory.ReadMembersAsync(jobIds, cancellationToken);

        public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => memory.MarkRunsDirtyAsync(runIds, cancellationToken);

        public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
            => memory.MarkRunsStaleAsync(runIds, cancellationToken);

        public ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.SetAsideRunSummaryAsync(runId, now, cancellationToken);

        public ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => memory.CountRunSummariesAsync(filter, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
            RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
            => memory.CountRunSummaryGroupsAsync(filter, limit, cancellationToken);

        private async ValueTask<Dictionary<Guid, RunSummaryRow>> StoredRowsAsync(CancellationToken cancellationToken)
        {
            var rows = new Dictionary<Guid, RunSummaryRow>();
            RunSummaryCursor? after = null;
            while (await memory.ListRunSummariesAsync(new() { After = after, Limit = memory.Bounds.MaxMonitorPageSize }, cancellationToken) is { Count: > 0 } page)
            {
                foreach (var row in page)
                {
                    rows[row.Summary.RunId] = row;
                }
                after = new RunSummaryCursor(page[^1].Summary.StartedAt, page[^1].Summary.RunId);
            }
            return rows;
        }

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => memory.GetStateBlobAsync(workflowId, address, cancellationToken);
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
