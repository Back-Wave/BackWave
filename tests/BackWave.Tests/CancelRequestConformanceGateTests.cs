using BackWave.Conformance;
using BackWave.Core;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the clauses that require a Success or an Unroutable outcome to clear a pending cancel request can
/// fail. Each planted fault keeps the request on one outcome path of an otherwise correct store and must turn
/// its clause red; the same store with no fault passes both clauses.
/// </summary>
public sealed class CancelRequestConformanceGateTests
{
    public enum Fault
    {
        None,
        SuccessKeepsTheRequest,
        UnroutableKeepsTheRequest,
        BatchSuccessKeepsTheRequest,
        BatchUnroutableKeepsTheRequest,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["single"] = s => s.Clause_5_6_SuccessOrUnroutable_WithACancelRequested_KeepsItsOutcome_AndClearsTheRequest(),
        ["batch"] = s => s.Clause_5_6b_Batch_SuccessOrUnroutable_WithACancelRequested_KeepsItsOutcome_AndClearsTheRequest(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.SuccessKeepsTheRequest, "single" },
        { Fault.UnroutableKeepsTheRequest, "single" },
        { Fault.BatchSuccessKeepsTheRequest, "batch" },
        { Fault.BatchUnroutableKeepsTheRequest, "batch" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
    {
        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](new PlantedSuite(fault)));
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task TheUnfaultedStore_PassesEveryClause(string clause)
    {
        await Clauses[clause](new PlantedSuite(Fault.None));
    }

    private sealed class PlantedSuite(Fault fault) : ConformanceSuite
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.None;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new KeepsTheRequestStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    /// <summary>
    /// The In-Memory store, except that a job whose cancel request met the faulted outcome path reads as if
    /// the request were still pending.
    /// </summary>
    private sealed class KeepsTheRequestStore(InMemoryJobStore memory, Fault fault) : DelegatingJobStore(memory), IJobStore
    {
        private readonly HashSet<Guid> _requested = [];
        private readonly HashSet<Guid> _kept = [];

        public new async ValueTask<CancelResult> CancelJobAsync(
            Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var result = await memory.CancelJobAsync(jobId, actor, now, cancellationToken);
            if (result == CancelResult.CancellationRequested)
            {
                _requested.Add(jobId);
            }
            return result;
        }

        public new async ValueTask<OutcomeResult> ReportOutcomeAsync(
            Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now,
            string? failureDetail = null, JobTags? addedTags = null, ReadOnlyMemory<byte>? output = null,
            CancellationToken cancellationToken = default)
        {
            var result = await memory.ReportOutcomeAsync(
                jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken);
            Keep(jobId, outcome, result, batch: false);
            return result;
        }

        public new async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
            IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var results = await memory.ReportOutcomesAsync(batch, now, cancellationToken);
            for (var i = 0; i < batch.Count; i++)
            {
                Keep(batch[i].JobId, batch[i].Outcome, results[i].Result, batch: true);
            }
            return results;
        }

        public new async ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var job = await memory.GetJobAsync(jobId, cancellationToken);
            return job is not null && _kept.Contains(jobId) ? job with { CancelRequested = true } : job;
        }

        private void Keep(Guid jobId, JobOutcome outcome, OutcomeResult result, bool batch)
        {
            var faulted = (fault, outcome, batch) switch
            {
                (Fault.SuccessKeepsTheRequest, JobOutcome.Success, false) => true,
                (Fault.UnroutableKeepsTheRequest, JobOutcome.Unroutable, false) => true,
                (Fault.BatchSuccessKeepsTheRequest, JobOutcome.Success, true) => true,
                (Fault.BatchUnroutableKeepsTheRequest, JobOutcome.Unroutable, true) => true,
                _ => false,
            };
            if (faulted && result == OutcomeResult.Applied && _requested.Contains(jobId))
            {
                _kept.Add(jobId);
            }
        }
    }
}
