using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the state blob clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes
/// from the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class StateBlobConformanceGateTests
{
    public enum Fault
    {
        None,
        OverwritesOnPut,
        CorruptsBytesOnRead,
        ReadsUnknownAsEmpty,
        TruncatesOverTheCap,
        StoresIntoMissingWorkflow,
        RacesConcurrentPuts,
        AcceptsAnyAddressLength,
        NeedsALease,
        KeepsBlobsAfterPurge,
        TearsAFaultedPut,
        IgnoresTheTransaction,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["idempotent"] = s => s.Clause_5_15_StateBlobs_APutIsIdempotent_TheFirstBytesStay(),
        ["exact bytes"] = s => s.Clause_5_15_StateBlobs_AGetReturnsTheExactBytesStored(),
        ["unknown address"] = s => s.Clause_5_15_StateBlobs_AnUnknownAddressReadsAsNull(),
        ["over the cap"] = s => s.Clause_5_15_StateBlobs_ABlobOverTheCap_IsRejected_AndNothingIsStored(),
        ["missing workflow"] = s => s.Clause_5_15_StateBlobs_APutIntoAMissingWorkflow_ReturnsWorkflowNotFound_AndStoresNothing(),
        ["concurrent puts"] = s => s.Clause_5_15_StateBlobs_ConcurrentPutsOfOneAddress_StoreItOnce(),
        ["address length"] = s => s.Clause_5_15_StateBlobs_AnAddressThatIsNot32Bytes_IsRejected(),
        ["no lease"] = s => s.Clause_5_15_StateBlobs_APutNeedsNoLease(),
        ["deleted with workflow"] = s => s.Clause_5_15_StateBlobs_BlobsAreDeletedWithTheWorkflowsLastMember(),
        ["faulted put"] = s => s.Clause_5_15_StateBlobs_APutInterruptedBeforeCommit_StoresNothing(),
        ["transaction"] = s => s.Clause_5_15_StateBlobs_APutCommitsAndRollsBackWithTheCallersTransaction(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.OverwritesOnPut, "idempotent" },
        { Fault.CorruptsBytesOnRead, "exact bytes" },
        { Fault.ReadsUnknownAsEmpty, "unknown address" },
        { Fault.TruncatesOverTheCap, "over the cap" },
        { Fault.StoresIntoMissingWorkflow, "missing workflow" },
        { Fault.RacesConcurrentPuts, "concurrent puts" },
        { Fault.AcceptsAnyAddressLength, "address length" },
        { Fault.NeedsALease, "no lease" },
        { Fault.KeepsBlobsAfterPurge, "deleted with workflow" },
        { Fault.TearsAFaultedPut, "faulted put" },
        { Fault.IgnoresTheTransaction, "transaction" },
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

        await Clauses[clause](new WithoutStateBlobs(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: StateBlobs not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutStateBlobs(new RecordingOutput(), ConformanceCapabilities.StateBlobs);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_15_StateBlobs_AnUnknownAddressReadsAsNull);

        Assert.Contains(nameof(IStateBlobStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_15_StateBlobs_AnUnknownAddressReadsAsNull);

        Assert.Contains("does not declare StateBlobs", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.StateBlobs | ConformanceCapabilities.FaultInjection;

        private PlantedStateBlobStore? _store;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedStateBlobStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault);
            return ValueTask.FromResult<IJobStore>(_store);
        }

        protected override ValueTask<IJobStore?> CreateFaultArmedStoreAsync(string failpoint)
            => ValueTask.FromResult<IJobStore?>(new PlantedStateBlobStore(_store!.Memory, fault, armed: true));

        protected override DbTransaction BeginTransaction(IJobStore store)
            => ((PlantedStateBlobStore)store).Memory.BeginTransaction();
    }

    private sealed class WithoutStateBlobs(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's state blobs with one planted fault. With <see cref="Fault.None"/> every call
    /// forwards to the In-Memory store unchanged.
    /// </summary>
    private sealed class PlantedStateBlobStore(InMemoryJobStore memory, Fault fault, bool armed = false)
        : DelegatingJobStore(memory), IStateBlobStore
    {
        private readonly Dictionary<(Guid, string), byte[]> _shadow = [];

        public InMemoryJobStore Memory => memory;

        public async ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (armed && fault != Fault.TearsAFaultedPut)
            {
                throw new FaultInjectedException("state-blob-put");
            }
            var key = (workflowId, Convert.ToHexString(address.Span));
            switch (fault)
            {
                case Fault.OverwritesOnPut when await memory.GetStateBlobAsync(workflowId, address, cancellationToken) is not null:
                    _shadow[key] = content.ToArray();
                    return StateBlobPutResult.Stored;
                case Fault.TruncatesOverTheCap when content.Length > memory.Bounds.MaxStateBlobBytes:
                    content = content[..memory.Bounds.MaxStateBlobBytes];
                    break;
                case Fault.AcceptsAnyAddressLength when address.Length != StateBlobAddress.Length:
                    return StateBlobPutResult.Stored;
                case Fault.NeedsALease when !await HasLeasedMemberAsync(workflowId, cancellationToken):
                    return StateBlobPutResult.WorkflowNotFound;
                case Fault.RacesConcurrentPuts:
                    var absent = await memory.GetStateBlobAsync(workflowId, address, cancellationToken) is null;
                    await Task.Delay(50, cancellationToken);
                    await memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);
                    return absent ? StateBlobPutResult.Stored : StateBlobPutResult.AlreadyPresent;
                case Fault.IgnoresTheTransaction:
                    transaction = null;
                    break;
            }

            var result = await memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);
            if (fault == Fault.StoresIntoMissingWorkflow && result == StateBlobPutResult.WorkflowNotFound)
            {
                _shadow[key] = content.ToArray();
                return StateBlobPutResult.Stored;
            }
            if (fault == Fault.KeepsBlobsAfterPurge && result == StateBlobPutResult.Stored)
            {
                _shadow[key] = content.ToArray();
            }
            if (armed)
            {
                throw new FaultInjectedException("state-blob-put");
            }
            return result;
        }

        public async ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.AcceptsAnyAddressLength && address.Length != StateBlobAddress.Length)
            {
                return null;
            }
            if (_shadow.TryGetValue((workflowId, Convert.ToHexString(address.Span)), out var shadowed)
                && (fault != Fault.KeepsBlobsAfterPurge || await memory.GetWorkflowAsync(workflowId, cancellationToken) is null))
            {
                return shadowed;
            }
            var stored = await memory.GetStateBlobAsync(workflowId, address, cancellationToken);
            return fault switch
            {
                Fault.CorruptsBytesOnRead when stored is { Length: > 0 } bytes => Flip(bytes),
                Fault.ReadsUnknownAsEmpty when stored is null => ReadOnlyMemory<byte>.Empty,
                _ => stored,
            };
        }

        private static ReadOnlyMemory<byte> Flip(ReadOnlyMemory<byte> bytes)
        {
            var copy = bytes.ToArray();
            copy[^1] ^= 0xFF;
            return copy;
        }

        private async Task<bool> HasLeasedMemberAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            if (await memory.GetWorkflowAsync(workflowId, cancellationToken) is not { } graph)
            {
                return false;
            }
            foreach (var member in graph.Members)
            {
                if ((await memory.GetJobAsync(member.JobId, cancellationToken))?.State == JobState.Leased)
                {
                    return true;
                }
            }
            return false;
        }
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
