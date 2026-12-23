using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

public sealed class JobOutputBatchConformanceGateTests
{
    public enum Fault
    {
        None,
        MapsAMissingOutputToEmpty,
        MapsAnUnknownIdToEmpty,
        DropsAnEmptyOutput,
        TruncatesALargeOutput,
        IgnoresThePageCap,
        GivesOneJobsOutputToAnother,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["own output"] = s => s.Clause_Output_Batch_EachJobMapsToWhatGetJobOutputReturns_OncePerId(),
        ["unknown or purged"] = s => s.Clause_Output_Batch_AnUnknownOrPurgedId_IsAbsent(),
        ["page bound"] = s => s.Clause_Output_Batch_ThePageBound_IsEnforced(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.MapsAMissingOutputToEmpty, "own output" },
        { Fault.MapsAnUnknownIdToEmpty, "own output" },
        { Fault.MapsAnUnknownIdToEmpty, "unknown or purged" },
        { Fault.DropsAnEmptyOutput, "own output" },
        { Fault.TruncatesALargeOutput, "own output" },
        { Fault.IgnoresThePageCap, "page bound" },
        { Fault.GivesOneJobsOutputToAnother, "own output" },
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

        await Clauses[clause](new WithoutJobOutputBatch(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: JobOutputBatch not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutJobOutputBatch(new RecordingOutput(), ConformanceCapabilities.JobOutputBatch);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_Output_Batch_AnUnknownOrPurgedId_IsAbsent);

        Assert.Contains(nameof(IJobOutputBatchStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_Output_Batch_AnUnknownOrPurgedId_IsAbsent);

        Assert.Contains("does not declare JobOutputBatch", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.JobOutputBatch;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedJobOutputBatchStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    private sealed class WithoutJobOutputBatch(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    private sealed class PlantedJobOutputBatchStore(InMemoryJobStore memory, Fault fault)
        : DelegatingJobStore(memory), IJobOutputBatchStore
    {
        private const int TruncatedBytes = 1_024;

        public async ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(
            IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        {
            IEnumerable<Guid> ids = fault == Fault.IgnoresThePageCap
                ? jobIds.Distinct()
                : JobOutputBatch.ValidatedDistinctIds(jobIds, memory.Bounds);
            var outputs = new Dictionary<Guid, ReadOnlyMemory<byte>>();
            foreach (var id in ids)
            {
                var exists = await memory.GetJobAsync(id, cancellationToken) is not null;
                switch (await memory.GetJobOutputAsync(id, cancellationToken))
                {
                    case null when fault == Fault.MapsAnUnknownIdToEmpty && !exists:
                    case null when fault == Fault.MapsAMissingOutputToEmpty && exists:
                        outputs[id] = ReadOnlyMemory<byte>.Empty;
                        break;
                    case { Length: 0 } when fault == Fault.DropsAnEmptyOutput:
                    case null:
                        break;
                    case { } output:
                        outputs[id] = fault == Fault.TruncatesALargeOutput && output.Length > TruncatedBytes ? output[..TruncatedBytes] : output;
                        break;
                }
            }
            if (fault == Fault.GivesOneJobsOutputToAnother && outputs.Count > 1)
            {
                var keys = outputs.Keys.ToList();
                var values = outputs.Values.ToList();
                return keys.Select((key, i) => (key, values[(i + 1) % values.Count])).ToDictionary(p => p.key, p => p.Item2);
            }
            return outputs;
        }
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
