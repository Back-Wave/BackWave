using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;

namespace BackWave.Tests;

[Collection(InvariantViolationCounterCollection.Name)] // raises the observer-fence violation a neighbor reads
public sealed class InMemoryConformanceTests(ITestOutputHelper output) : ConformanceSuite(output)
{
    protected override ConformanceCapabilities Capabilities
        => ConformanceCapabilities.NextDue
        | ConformanceCapabilities.LeaseRelinquish
        | ConformanceCapabilities.ObserverReportOutcomes
        | ConformanceCapabilities.PumpStatuses
        | ConformanceCapabilities.PurgeWalks
        | ConformanceCapabilities.StateBlobs
        | ConformanceCapabilities.RunIndex
        | ConformanceCapabilities.SignalInbox
        | ConformanceCapabilities.AgentControls
        | ConformanceCapabilities.GovernanceAudit
        | ConformanceCapabilities.Budgets
        | ConformanceCapabilities.RunContinuation
        | ConformanceCapabilities.JobHistoryBatch
        | ConformanceCapabilities.JobOutputBatch
        | ConformanceCapabilities.RunSummary;

    protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        => ValueTask.FromResult<IJobStore>(new InMemoryJobStore(historyPolicy: historyPolicy));

    protected override DbTransaction BeginTransaction(IJobStore store)
        => ((InMemoryJobStore)store).BeginTransaction();
}
