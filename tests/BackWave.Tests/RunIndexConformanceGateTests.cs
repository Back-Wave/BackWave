using System.Data.Common;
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
        MatchesCaseInsensitively,
        AcceptsAnyPageSize,
        TearsAFaultedStart,
        RacesConcurrentStarts,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["writes every part"] = s => s.Clause_5_16_RunIndex_ARunStart_WritesTheWorkflowTheBlobAndTheRows(),
        ["rejected start"] = s => s.Clause_5_16_RunIndex_ARejectedRunStart_WritesNothing(),
        ["deleted with workflow"] = s => s.Clause_5_16_RunIndex_RowsAreDeletedWithTheWorkflowsLastMember(),
        ["pages in order"] = s => s.Clause_5_16_RunIndex_TheLookupPagesTenThousandRuns_InOrder_WithNoDuplicateAndNoGap(),
        ["exact match"] = s => s.Clause_5_16_RunIndex_TheLookupMatchesTheKeyAndTheValueExactly(),
        ["page size"] = s => s.Clause_5_16_RunIndex_APageSizeOutOfRange_IsRejected(),
        ["faulted start"] = s => s.Clause_5_16_RunIndex_ARunStartInterruptedBeforeCommit_WritesNothing(),
        ["concurrent starts"] = s => s.Clause_5_16_RunIndex_ConcurrentStartsOfOneRun_WriteItOnce(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.StartsWithoutTheBlob, "writes every part" },
        { Fault.IndexesARejectedStart, "rejected start" },
        { Fault.KeepsRowsAfterPurge, "deleted with workflow" },
        { Fault.RepeatsTheCursorRow, "pages in order" },
        { Fault.MatchesCaseInsensitively, "exact match" },
        { Fault.AcceptsAnyPageSize, "page size" },
        { Fault.TearsAFaultedStart, "faulted start" },
        { Fault.RacesConcurrentStarts, "concurrent starts" },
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

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.RunIndex | ConformanceCapabilities.FaultInjection;

        private PlantedRunIndexStore? _store;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedRunIndexStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault);
            return ValueTask.FromResult<IJobStore>(_store);
        }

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
    /// index that the lookup adds to the store's own rows.
    /// </summary>
    private sealed class PlantedRunIndexStore(InMemoryJobStore memory, Fault fault, bool armed = false)
        : DelegatingJobStore(memory), IRunIndexStore, IStateBlobStore
    {
        private readonly Dictionary<(string, string), SortedSet<Guid>> _shadow = [];

        public InMemoryJobStore Memory => memory;

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, CancellationToken cancellationToken = default)
        {
            if (armed && fault != Fault.TearsAFaultedStart)
            {
                throw new FaultInjectedException("run-start");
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
                    await Task.Delay(50, cancellationToken);
                    var raced = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken);
                    if (absent && raced == WorkflowEnqueueResult.DuplicateWorkflow)
                    {
                        Shadow(workflow.WorkflowId, attributes);
                        return WorkflowEnqueueResult.Ok;
                    }
                    return raced;
                case Fault.IndexesARejectedStart:
                    try
                    {
                        var started = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken);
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
            }

            var result = await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, cancellationToken);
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
            if (fault == Fault.AcceptsAnyPageSize)
            {
                limit = Math.Clamp(limit, 1, memory.Bounds.MaxMonitorPageSize);
            }
            if (fault == Fault.MatchesCaseInsensitively)
            {
                value = value.ToLowerInvariant();
            }
            var page = await memory.FindRunsAsync(key, value, after, limit, cancellationToken);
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
