using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the job history batch clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// batch read and must turn its clause red; the same read with no fault passes every clause, so each red comes from
/// the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class JobHistoryBatchConformanceGateTests
{
    public enum Fault
    {
        None,
        ReturnsNewestFirst,
        MapsAnUnknownIdToEmpty,
        OmitsAJobWithNoHistory,
        IgnoresThePageCap,
        DoublesARepeatedId,
        GivesOneJobsRowsToAnother,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["own history"] = s => s.Clause_5_12_JobHistoryBatch_EachJobMapsToItsOwnHistory_OldestFirst_OncePerId(),
        ["unknown or purged"] = s => s.Clause_5_12_JobHistoryBatch_AnUnknownOrPurgedId_IsAbsent(),
        ["history off"] = s => s.Clause_5_12_JobHistoryBatch_WithHistoryOff_AnExistingJobMapsToAnEmptyList(),
        ["page bound"] = s => s.Clause_5_12_JobHistoryBatch_ThePageBound_IsEnforced(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.ReturnsNewestFirst, "own history" },
        { Fault.MapsAnUnknownIdToEmpty, "unknown or purged" },
        { Fault.MapsAnUnknownIdToEmpty, "history off" },
        { Fault.OmitsAJobWithNoHistory, "history off" },
        { Fault.IgnoresThePageCap, "page bound" },
        { Fault.DoublesARepeatedId, "own history" },
        { Fault.GivesOneJobsRowsToAnother, "own history" },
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

        await Clauses[clause](new WithoutJobHistoryBatch(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: JobHistoryBatch not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutJobHistoryBatch(new RecordingOutput(), ConformanceCapabilities.JobHistoryBatch);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_12_JobHistoryBatch_AnUnknownOrPurgedId_IsAbsent);

        Assert.Contains(nameof(IJobHistoryBatchStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_12_JobHistoryBatch_AnUnknownOrPurgedId_IsAbsent);

        Assert.Contains("does not declare JobHistoryBatch", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.JobHistoryBatch;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedJobHistoryBatchStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    private sealed class WithoutJobHistoryBatch(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// A batch read built from the per-job reads of the In-Memory store, with one planted fault. With
    /// <see cref="Fault.None"/> it is the contract: each existing job once, mapped to its own history.
    /// </summary>
    private sealed class PlantedJobHistoryBatchStore(InMemoryJobStore memory, Fault fault)
        : DelegatingJobStore(memory), IJobHistoryBatchStore
    {
        public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> GetJobHistoriesAsync(
            IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        {
            IEnumerable<Guid> ids = fault == Fault.IgnoresThePageCap
                ? jobIds.Distinct()
                : JobHistoryBatch.DistinctIds(jobIds, memory.Bounds);
            if (fault == Fault.DoublesARepeatedId)
            {
                ids = jobIds;
            }
            var histories = new Dictionary<Guid, List<JobTransition>>();
            foreach (var id in ids)
            {
                if (await memory.GetJobAsync(id, cancellationToken) is null)
                {
                    if (fault == Fault.MapsAnUnknownIdToEmpty)
                    {
                        histories[id] = [];
                    }
                    continue;
                }
                var history = await memory.GetJobHistoryAsync(id, cancellationToken);
                if (history.Count == 0 && fault == Fault.OmitsAJobWithNoHistory)
                {
                    continue;
                }
                if (!histories.TryGetValue(id, out var rows))
                {
                    histories[id] = rows = [];
                }
                rows.AddRange(fault == Fault.ReturnsNewestFirst ? history.Reverse() : history);
            }
            if (fault == Fault.GivesOneJobsRowsToAnother && histories.Count > 1)
            {
                var keys = histories.Keys.ToList();
                var values = histories.Values.ToList();
                return keys.Select((key, i) => (key, values[(i + 1) % values.Count]))
                    .ToDictionary(p => p.key, p => (IReadOnlyList<JobTransition>)p.Item2);
            }
            return histories.ToDictionary(p => p.Key, p => (IReadOnlyList<JobTransition>)p.Value);
        }
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
