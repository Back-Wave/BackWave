using System.Data.Common;
using BackWave.Conformance;
using BackWave.Core;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Sdk;

namespace BackWave.Tests;

public sealed class WorkflowMemberReadConformanceGateTests
{
    public enum Fault
    {
        None,
        TheWorkflowReadShowsNoAttempt,
        TheWorkflowReadShowsNoTerminalTime,
        TheWorkflowReadShowsARetryDueEarlier,
        TheWorkflowReadShowsALeasedMemberScheduled,
        TheWorkflowReadShowsAnotherSequence,
        AnAppendedMemberSortsFirst,
    }

    public static TheoryData<Fault> PlantedFaults =>
    [
        Fault.TheWorkflowReadShowsNoAttempt,
        Fault.TheWorkflowReadShowsNoTerminalTime,
        Fault.TheWorkflowReadShowsARetryDueEarlier,
        Fault.TheWorkflowReadShowsALeasedMemberScheduled,
        Fault.TheWorkflowReadShowsAnotherSequence,
        Fault.AnAppendedMemberSortsFirst,
    ];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsTheClauseRed(Fault fault)
    {
        await Assert.ThrowsAnyAsync<XunitException>(
            () => new PlantedSuite(fault).Clause_Workflow_MembersReadAsTheirJobs_AndAnAppendedMemberSortsAfterEveryEarlierOne());
    }

    [Fact]
    public async Task TheUnfaultedStore_PassesTheClause()
    {
        await new PlantedSuite(Fault.None).Clause_Workflow_MembersReadAsTheirJobs_AndAnAppendedMemberSortsAfterEveryEarlierOne();
    }

    private sealed class PlantedSuite(Fault fault) : ConformanceSuite
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.None;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new FaultedMemberReadStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));
    }

    private sealed class FaultedMemberReadStore(InMemoryJobStore memory, Fault fault) : DelegatingJobStore(memory), IJobStore
    {
        private readonly List<Guid> _appended = [];

        public new async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
            WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var result = await memory.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken);
            if (workflow.IsAppend && result == WorkflowEnqueueResult.Ok)
            {
                _appended.AddRange(workflow.Members.Select(m => m.JobId));
            }
            return result;
        }

        public new async ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            var job = await memory.GetJobAsync(jobId, cancellationToken);
            return job is not null && fault == Fault.AnAppendedMemberSortsFirst ? Resequenced(job) : job;
        }

        public new async ValueTask<WorkflowGraph?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => await memory.GetWorkflowAsync(workflowId, cancellationToken) is { } graph
                ? graph with { Members = [.. graph.Members.Select(Faulted)] }
                : null;

        private JobRecord Faulted(JobRecord member) => fault switch
        {
            Fault.TheWorkflowReadShowsNoAttempt => member with { Attempt = 0 },
            Fault.TheWorkflowReadShowsNoTerminalTime => member with { TerminalAt = null },
            Fault.TheWorkflowReadShowsARetryDueEarlier when member is { State: JobState.Scheduled, Attempt: > 0 } => member with { DueTime = member.DueTime.AddMinutes(-1) },
            Fault.TheWorkflowReadShowsALeasedMemberScheduled when member.State == JobState.Leased => member with { State = JobState.Scheduled },
            Fault.TheWorkflowReadShowsAnotherSequence => member with { Sequence = member.Sequence + 1 },
            Fault.AnAppendedMemberSortsFirst => Resequenced(member),
            _ => member,
        };

        private JobRecord Resequenced(JobRecord job)
            => _appended.IndexOf(job.JobId) is var at and >= 0 ? job with { Sequence = -_appended.Count + at } : job;
    }
}
