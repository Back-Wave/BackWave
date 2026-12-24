using System.Data.Common;
using System.Data.SqlTypes;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the run index clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes
/// from the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class RunIndexConformanceGateTests
{
    public enum Fault
    {
        None,
        StartsWithoutTheBlob,
        IndexesARejectedStart,
        KeepsRowsAfterPurge,
        RepeatsTheCursorRow,
        EndsAPageEarly,
        MatchesCaseInsensitively,
        AcceptsAPageSizeOfZero,
        IgnoresThePageCap,
        TearsAFaultedStart,
        RacesConcurrentStarts,
        IgnoresTheCallersTransaction,
        ReadsNoRowsById,
        IgnoresTheSummary,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["writes every part"] = s => s.Clause_5_16_RunIndex_ARunStart_WritesTheWorkflowTheBlobAndTheRows(),
        ["rejected start"] = s => s.Clause_5_16_RunIndex_ARejectedRunStart_WritesNothing(),
        ["deleted with workflow"] = s => s.Clause_5_16_RunIndex_RowsAreDeletedWithTheWorkflowsLastMember(),
        ["pages"] = s => s.Clause_5_16_RunIndex_TheLookupPagesTenThousandRuns_WithNoDuplicateAndNoGap(),
        ["exact match"] = s => s.Clause_5_16_RunIndex_TheLookupMatchesTheKeyAndTheValueExactly(),
        ["page size"] = s => s.Clause_5_16_RunIndex_APageSizeBelowOne_IsRejected_AndOneAboveTheCap_IsClamped(),
        ["faulted start"] = s => s.Clause_5_16_RunIndex_ARunStartInterruptedBeforeCommit_WritesNothing(),
        ["caller transaction"] = s => s.Clause_5_16_RunIndex_ARunStartCommitsAndRollsBackWithTheCallersTransaction(),
        ["concurrent starts"] = s => s.Clause_5_16_RunIndex_ConcurrentStartsOfOneRun_WriteItOnce(),
        ["rows by id"] = s => s.Clause_5_16_RunIndex_AWorkflowsRows_ReadBackByItsId(),
        ["summary"] = s => s.Clause_5_16_RunIndex_AStartWithASummary_ThrowsNotSupported_WhenTheStoreKeepsNoRunSummaries(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.StartsWithoutTheBlob, "writes every part" },
        { Fault.IndexesARejectedStart, "rejected start" },
        { Fault.KeepsRowsAfterPurge, "deleted with workflow" },
        { Fault.RepeatsTheCursorRow, "pages" },
        { Fault.EndsAPageEarly, "pages" },
        { Fault.MatchesCaseInsensitively, "exact match" },
        { Fault.AcceptsAPageSizeOfZero, "page size" },
        { Fault.IgnoresThePageCap, "page size" },
        { Fault.TearsAFaultedStart, "faulted start" },
        { Fault.IgnoresTheCallersTransaction, "caller transaction" },
        { Fault.RacesConcurrentStarts, "concurrent starts" },
        { Fault.ReadsNoRowsById, "rows by id" },
        { Fault.IgnoresTheSummary, "summary" },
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

    // Random ids land in either order, so each clause runs several times to expose a Guid-order assumption.
    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreThatPagesInSqlServerUniqueidentifierOrder_PassesEveryClause(string clause)
    {
        var output = new RecordingOutput();

        for (var run = 0; run < (clause == "pages" ? 1 : 16); run++)
        {
            await Clauses[clause](new PlantedSuite(Fault.None, output, pagesInSqlServerOrder: true));
        }

        Assert.Empty(output.Lines);
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreWithoutTheCapability_SkipsEveryClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new WithoutRunIndex(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: RunIndex not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutRunIndex(new RecordingOutput(), ConformanceCapabilities.RunIndex);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_16_RunIndex_TheLookupMatchesTheKeyAndTheValueExactly);

        Assert.Contains(nameof(IRunIndexStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_16_RunIndex_TheLookupMatchesTheKeyAndTheValueExactly);

        Assert.Contains("does not declare RunIndex", failure.Message);
    }

    private sealed class PlantedSuite(
        Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null, bool pagesInSqlServerOrder = false)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.RunIndex | ConformanceCapabilities.FaultInjection;

        private PlantedRunIndexStore? _store;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedRunIndexStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault, pagesInSqlServerOrder: pagesInSqlServerOrder);
            return ValueTask.FromResult<IJobStore>(_store);
        }

        protected override DbTransaction BeginTransaction(IJobStore store) => _store!.Memory.BeginTransaction();

        protected override ValueTask<IJobStore?> CreateFaultArmedStoreAsync(string failpoint)
            => ValueTask.FromResult<IJobStore?>(new PlantedRunIndexStore(_store!.Memory, fault, armed: true));
    }

    private sealed class WithoutRunIndex(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's run index with one planted fault. With <see cref="Fault.None"/> every call
    /// forwards to the In-Memory store unchanged. Rows a fault writes outside the store live in a shadow
    /// index that the lookup adds to the store's own rows. With <paramref name="pagesInSqlServerOrder"/>, the
    /// lookup pages in the order SQL Server sorts a <c>uniqueidentifier</c>, which is not Guid order.
    /// </summary>
    private sealed class PlantedRunIndexStore(InMemoryJobStore memory, Fault fault, bool armed = false, bool pagesInSqlServerOrder = false)
        : DelegatingJobStore(memory), IRunIndexStore, IStateBlobStore
    {
        private readonly Dictionary<(string, string), SortedSet<Guid>> _shadow = [];
        private readonly TaskCompletionSource _twoRacersReadAbsent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _racersThatRead;

        public InMemoryJobStore Memory => memory;

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (armed && fault != Fault.TearsAFaultedStart)
            {
                throw new FaultInjectedException("run-start");
            }
            if (summary is not null && fault != Fault.IgnoresTheSummary)
            {
                throw new NotSupportedException("This store keeps no run summaries.");
            }
            switch (fault)
            {
                case Fault.StartsWithoutTheBlob:
                    var created = await memory.EnqueueWorkflowAsync(workflow, now, cancellationToken: cancellationToken);
                    if (created == WorkflowEnqueueResult.Ok)
                    {
                        Shadow(workflow.WorkflowId, attributes);
                    }
                    return created;
                case Fault.RacesConcurrentStarts:
                    var absent = await memory.GetWorkflowAsync(workflow.WorkflowId, cancellationToken) is null;
                    if (Interlocked.Increment(ref _racersThatRead) >= 2)
                    {
                        _twoRacersReadAbsent.TrySetResult();
                    }
                    await _twoRacersReadAbsent.Task.WaitAsync(cancellationToken);
                    var raced = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken: cancellationToken);
                    if (absent && raced == WorkflowEnqueueResult.DuplicateWorkflow)
                    {
                        Shadow(workflow.WorkflowId, attributes);
                        return WorkflowEnqueueResult.Ok;
                    }
                    return raced;
                case Fault.IndexesARejectedStart:
                    try
                    {
                        var started = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken: cancellationToken);
                        if (started != WorkflowEnqueueResult.Ok)
                        {
                            Shadow(workflow.WorkflowId, attributes);
                        }
                        return started;
                    }
                    catch
                    {
                        Shadow(workflow.WorkflowId, attributes);
                        throw;
                    }
                case Fault.IgnoresTheCallersTransaction:
                    return await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken: cancellationToken);
            }

            var result = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, null, transaction, cancellationToken);
            if (fault == Fault.KeepsRowsAfterPurge && result == WorkflowEnqueueResult.Ok)
            {
                Shadow(workflow.WorkflowId, attributes);
            }
            if (armed)
            {
                throw new FaultInjectedException("run-start");
            }
            return result;
        }

        public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
            string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.AcceptsAPageSizeOfZero)
            {
                limit = Math.Max(limit, 1);
            }
            if (fault == Fault.IgnoresThePageCap && limit > memory.Bounds.MaxMonitorPageSize)
            {
                var first = await memory.FindRunsAsync(key, value, after, limit, cancellationToken);
                var rest = first.Count > 0 ? await memory.FindRunsAsync(key, value, first[^1], limit, cancellationToken) : [];
                return [.. first, .. rest.Take(limit - first.Count)];
            }
            if (pagesInSqlServerOrder)
            {
                return await FindInSqlServerOrderAsync(key, value, after, Math.Min(limit, memory.Bounds.MaxMonitorPageSize), cancellationToken);
            }
            if (fault == Fault.MatchesCaseInsensitively)
            {
                value = value.ToLowerInvariant();
            }
            var page = await memory.FindRunsAsync(key, value, after, limit, cancellationToken);
            if (fault == Fault.EndsAPageEarly && page.Count > 1)
            {
                return [.. page.SkipLast(1)];
            }
            if (fault == Fault.RepeatsTheCursorRow && after is { } cursor)
            {
                return [cursor, .. page.Take(limit - 1)];
            }
            if (!_shadow.TryGetValue((key, value), out var shadowed))
            {
                return page;
            }
            return [.. page.Concat(shadowed).Distinct().Where(id => after is null || id.CompareTo(after.Value) > 0).Order().Take(limit)];
        }

        private async ValueTask<IReadOnlyList<Guid>> FindInSqlServerOrderAsync(
            string key, string value, Guid? after, int limit, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
            var all = new List<Guid>();
            Guid? cursor = null;
            while (await memory.FindRunsAsync(key, value, cursor, memory.Bounds.MaxMonitorPageSize, cancellationToken) is { Count: > 0 } page)
            {
                all.AddRange(page);
                cursor = page[^1];
            }
            var ordered = all.OrderBy(id => new SqlGuid(id)).ToList();
            var start = after is { } from ? ordered.FindIndex(id => new SqlGuid(id).CompareTo(new SqlGuid(from)) > 0) : 0;
            return start < 0 ? [] : [.. ordered.Skip(start).Take(limit)];
        }

        public async ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => fault == Fault.ReadsNoRowsById ? [] : await memory.GetRunAttributesAsync(workflowId, cancellationToken);

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => memory.GetStateBlobAsync(workflowId, address, cancellationToken);

        private void Shadow(Guid workflowId, IReadOnlyCollection<RunAttribute> attributes)
        {
            lock (_shadow)
            {
                foreach (var attribute in attributes)
                {
                    if (!_shadow.TryGetValue((attribute.Key, attribute.Value), out var runs))
                    {
                        runs = [];
                        _shadow[(attribute.Key, attribute.Value)] = runs;
                    }
                    runs.Add(workflowId);
                }
            }
        }
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
