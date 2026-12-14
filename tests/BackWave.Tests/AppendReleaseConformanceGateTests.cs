using System.Data.Common;
using BackWave.Conformance;
using BackWave.Core;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the clause that pins how an appended member gated on an existing member is released can fail. Each
/// planted fault breaks one guarantee and must turn the clause red; the same store with no fault passes it.
/// The latch faults are planted on read: the In-Memory store writes correctly, and an appended member reads
/// back as if its latch had not resolved, or had resolved the wrong way.
/// </summary>
public sealed class AppendReleaseConformanceGateTests
{
    public enum Fault
    {
        None,
        ATerminalParentLeavesTheAppendAwaiting,
        TheParentsCancelLeavesTheChildAwaiting,
        TheParentsCancelReleasesTheOnSuccessSibling,
        ARepeatAppendIsOk,
    }

    public static TheoryData<Fault> PlantedFaults =>
    [
        Fault.ATerminalParentLeavesTheAppendAwaiting,
        Fault.TheParentsCancelLeavesTheChildAwaiting,
        Fault.TheParentsCancelReleasesTheOnSuccessSibling,
        Fault.ARepeatAppendIsOk,
    ];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsTheClauseRed(Fault fault)
    {
        await Assert.ThrowsAnyAsync<XunitException>(() => new PlantedSuite(fault).Clause_Workflow_AnAppendGatedOnAnyTerminal_IsReleasedByItsParentsEnd());
    }

    [Fact]
    public async Task TheUnfaultedStore_PassesTheClause()
    {
        await new PlantedSuite(Fault.None).Clause_Workflow_AnAppendGatedOnAnyTerminal_IsReleasedByItsParentsEnd();
    }

    private sealed class PlantedSuite(Fault fault) : ConformanceSuite
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.None;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new FaultedAppendStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    /// <summary>The In-Memory store, except that an appended member reads back with the faulted latch, or a repeat append reads as new.</summary>
    private sealed class FaultedAppendStore(InMemoryJobStore memory, Fault fault) : DelegatingJobStore(memory), IJobStore
    {
        private readonly Dictionary<Guid, (DependencyMode Mode, JobState AtAppend)> _appended = [];

        public new async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
            WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var result = await memory.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken);
            if (workflow.IsAppend && result == WorkflowEnqueueResult.Ok)
            {
                foreach (var member in workflow.Members.Where(m => m.Parents.Count > 0))
                {
                    _appended[member.JobId] = (member.Mode, (await memory.GetJobAsync(member.JobId, cancellationToken))!.State);
                }
            }
            return result == WorkflowEnqueueResult.DuplicateMember && fault == Fault.ARepeatAppendIsOk ? WorkflowEnqueueResult.Ok : result;
        }

        public new async ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var job = await memory.GetJobAsync(jobId, cancellationToken);
            if (job is null || !_appended.TryGetValue(jobId, out var appended))
            {
                return job;
            }
            return (fault, appended.Mode, appended.AtAppend, job.State) switch
            {
                (Fault.ATerminalParentLeavesTheAppendAwaiting, DependencyMode.OnAnyTerminal, JobState.Scheduled, JobState.Scheduled)
                    => job with { State = JobState.AwaitingParent },
                (Fault.TheParentsCancelLeavesTheChildAwaiting, DependencyMode.OnAnyTerminal, JobState.AwaitingParent, JobState.Scheduled)
                    => job with { State = JobState.AwaitingParent },
                (Fault.TheParentsCancelReleasesTheOnSuccessSibling, DependencyMode.OnSuccess, JobState.AwaitingParent, JobState.Cancelled)
                    => job with { State = JobState.Scheduled },
                _ => job,
            };
        }
    }
}
