using System.Data.Common;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// Forwards every member of the job store and of each Agents capability to <see cref="Inner"/>, each method
/// through <see cref="Call{T}"/>, so a subclass sees every call in one place and overrides only what it changes.
/// It declares every member, default ones too, so no call can skip a wrapper through an interface default.
/// </summary>
internal abstract class ForwardingStore<TInner>(TInner inner)
    : IJobStore, IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore, IRunContinuationStore, IJobHistoryBatchStore, IJobOutputBatchStore, IAgentRunSummaryStore
    where TInner : class, IJobStore, IStateBlobStore, IRunIndexStore, ISignalInboxStore, IAgentControlStore, IGovernanceAuditStore, IBudgetStore, IRunContinuationStore, IJobHistoryBatchStore, IJobOutputBatchStore, IAgentRunSummaryStore
{
    protected TInner Inner { get; } = inner;

    protected virtual ValueTask<T> Call<T>(string method, object?[] arguments, Func<ValueTask<T>> inner) => inner();

    protected virtual ValueTask Call(string method, object?[] arguments, Func<ValueTask> inner) => inner();

    public virtual bool SupportsTransactionalEnqueue => Inner.SupportsTransactionalEnqueue;

    public virtual JobHistoryPolicy HistoryPolicy => Inner.HistoryPolicy;

    public virtual StoreBounds Bounds => Inner.Bounds;

    public virtual ValueTask<EnqueueResult> EnqueueAsync(NewJob job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(EnqueueAsync), [job, now, transaction], () => Inner.EnqueueAsync(job, now, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<JobRecord>> ClaimAsync(ClaimRequest request, CancellationToken cancellationToken = default)
        => Call(nameof(ClaimAsync), [request], () => Inner.ClaimAsync(request, cancellationToken));

    public virtual ValueTask<ClaimResult> ClaimBatchAsync(ClaimRequest request, CancellationToken cancellationToken = default)
        => Call(nameof(ClaimBatchAsync), [request], () => Inner.ClaimBatchAsync(request, cancellationToken));

    public virtual ValueTask<OutcomeResult> ReportOutcomeAsync(Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now, string? failureDetail = null, JobTags? addedTags = null, ReadOnlyMemory<byte>? output = null, CancellationToken cancellationToken = default)
        => Call(nameof(ReportOutcomeAsync), [jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output], () => Inner.ReportOutcomeAsync(jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken));

    public virtual ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(ReportOutcomesAsync), [batch, now], () => Inner.ReportOutcomesAsync(batch, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<HeartbeatResult>> HeartbeatAsync(string workerId, IReadOnlyList<Guid> jobIds, TimeSpan leaseDuration, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(HeartbeatAsync), [workerId, jobIds, leaseDuration, now], () => Inner.HeartbeatAsync(workerId, jobIds, leaseDuration, now, cancellationToken));

    public virtual ValueTask<int> ExpireLeasesAsync(DateTimeOffset now, int maxJobs, IReadOnlyList<string> queues, Core.RetryDisposition disposition, CancellationToken cancellationToken = default)
        => Call(nameof(ExpireLeasesAsync), [now, maxJobs, queues, disposition], () => Inner.ExpireLeasesAsync(now, maxJobs, queues, disposition, cancellationToken));

    public virtual ValueTask<int> RelinquishLeasesAsync(string workerId, DateTimeOffset now, Core.RetryDisposition disposition, CancellationToken cancellationToken = default)
        => Call(nameof(RelinquishLeasesAsync), [workerId, now, disposition], () => Inner.RelinquishLeasesAsync(workerId, now, disposition, cancellationToken));

    public virtual ValueTask<CancelResult> CancelJobAsync(Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(CancelJobAsync), [jobId, actor, now], () => Inner.CancelJobAsync(jobId, actor, now, cancellationToken));

    public virtual ValueTask<RequeueResult> RequeueAsync(Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(RequeueAsync), [jobId, actor, now], () => Inner.RequeueAsync(jobId, actor, now, cancellationToken));

    public virtual ValueTask<RescheduleResult> RescheduleAsync(Guid jobId, DateTimeOffset dueTime, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(RescheduleAsync), [jobId, dueTime, actor, now, transaction], () => Inner.RescheduleAsync(jobId, dueTime, actor, now, transaction, cancellationToken));

    public virtual ValueTask PauseQueueAsync(string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(PauseQueueAsync), [queue, actor, now], () => Inner.PauseQueueAsync(queue, actor, now, cancellationToken));

    public virtual ValueTask ResumeQueueAsync(string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(ResumeQueueAsync), [queue, actor, now], () => Inner.ResumeQueueAsync(queue, actor, now, cancellationToken));

    public virtual ValueTask<TriggerScheduleResult> TriggerScheduleNowAsync(string scheduleId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(TriggerScheduleNowAsync), [scheduleId, actor, now], () => Inner.TriggerScheduleNowAsync(scheduleId, actor, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<OperatorAuditRecord>> ListAuditRecordsAsync(string target, CancellationToken cancellationToken = default)
        => Call(nameof(ListAuditRecordsAsync), [target], () => Inner.ListAuditRecordsAsync(target, cancellationToken));

    public virtual ValueTask UpsertScheduleAsync(ScheduleRecord schedule, CancellationToken cancellationToken = default)
        => Call(nameof(UpsertScheduleAsync), [schedule], () => Inner.UpsertScheduleAsync(schedule, cancellationToken));

    public virtual ValueTask RemoveScheduleAsync(string scheduleId, CancellationToken cancellationToken = default)
        => Call(nameof(RemoveScheduleAsync), [scheduleId], () => Inner.RemoveScheduleAsync(scheduleId, cancellationToken));

    public virtual ValueTask<IReadOnlyList<ScheduleSnapshot>> ListSchedulesAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListSchedulesAsync), [], () => Inner.ListSchedulesAsync(cancellationToken));

    public virtual ValueTask<int> MintDueAsync(IReadOnlyList<Core.MintDecision> decisions, CancellationToken cancellationToken = default)
        => Call(nameof(MintDueAsync), [decisions], () => Inner.MintDueAsync(decisions, cancellationToken));

    public virtual ValueTask SetConcurrencyLimitAsync(string queue, int? limit, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(SetConcurrencyLimitAsync), [queue, limit, actor, now], () => Inner.SetConcurrencyLimitAsync(queue, limit, actor, now, cancellationToken));

    public virtual ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        => Call(nameof(GetJobAsync), [jobId], () => Inner.GetJobAsync(jobId, cancellationToken));

    public virtual ValueTask<ReadOnlyMemory<byte>?> GetJobOutputAsync(Guid jobId, CancellationToken cancellationToken = default)
        => Call(nameof(GetJobOutputAsync), [jobId], () => Inner.GetJobOutputAsync(jobId, cancellationToken));

    public virtual ValueTask<IReadOnlyDictionary<Guid, ReadOnlyMemory<byte>>> GetJobOutputsAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        => Call(nameof(GetJobOutputsAsync), [jobIds], () => Inner.GetJobOutputsAsync(jobIds, cancellationToken));

    public virtual ValueTask<IReadOnlyList<JobTransition>> GetJobHistoryAsync(Guid jobId, CancellationToken cancellationToken = default)
        => Call(nameof(GetJobHistoryAsync), [jobId], () => Inner.GetJobHistoryAsync(jobId, cancellationToken));

    public virtual ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> GetJobHistoriesAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        => Call(nameof(GetJobHistoriesAsync), [jobIds], () => Inner.GetJobHistoriesAsync(jobIds, cancellationToken));

    public virtual ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
        IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(WriteRunSummariesAsync), [writes, now], () => Inner.WriteRunSummariesAsync(writes, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => Call(nameof(ReadRunMembersAsync), [runIds], () => Inner.ReadRunMembersAsync(runIds, cancellationToken));

    public virtual ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        => Call(nameof(ReadMembersAsync), [jobIds], () => Inner.ReadMembersAsync(jobIds, cancellationToken));

    public virtual ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => Call(nameof(MarkRunsDirtyAsync), [runIds], () => Inner.MarkRunsDirtyAsync(runIds, cancellationToken));

    public virtual ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        => Call(nameof(MarkRunsStaleAsync), [runIds], () => Inner.MarkRunsStaleAsync(runIds, cancellationToken));

    public virtual ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(SetAsideRunSummaryAsync), [runId, now], () => Inner.SetAsideRunSummaryAsync(runId, now, cancellationToken));

    public virtual ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
        => Call(nameof(ReconcileRunSummariesAsync), [limit, endedBefore], () => Inner.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken));

    public virtual ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(ClaimDirtyRunSummariesAsync), [query, now], () => Inner.ClaimDirtyRunSummariesAsync(query, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(ListRunSummariesAsync), [query], () => Inner.ListRunSummariesAsync(query, cancellationToken));

    public virtual ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
        => Call(nameof(CountRunSummariesAsync), [filter, limit], () => Inner.CountRunSummariesAsync(filter, limit, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
        => Call(nameof(CountRunSummaryGroupsAsync), [filter, limit], () => Inner.CountRunSummaryGroupsAsync(filter, limit, cancellationToken));

    public virtual ValueTask<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(ListJobsAsync), [query], () => Inner.ListJobsAsync(query, cancellationToken));

    public virtual ValueTask<long> CountMatchingJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(CountMatchingJobsAsync), [query], () => Inner.CountMatchingJobsAsync(query, cancellationToken));

    public virtual ValueTask<IReadOnlyList<QueueStateCount>> CountJobsAsync(CancellationToken cancellationToken = default)
        => Call(nameof(CountJobsAsync), [], () => Inner.CountJobsAsync(cancellationToken));

    public virtual ValueTask<IReadOnlyList<TagFacet>> FacetAsync(string key, JobQuery? baseQuery = null, int maxResults = int.MaxValue, CancellationToken cancellationToken = default)
        => Call(nameof(FacetAsync), [key, baseQuery, maxResults], () => Inner.FacetAsync(key, baseQuery, maxResults, cancellationToken));

    public virtual ValueTask<IReadOnlyList<TagSuggestion>> SuggestTagsAsync(TagSuggestQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(SuggestTagsAsync), [query], () => Inner.SuggestTagsAsync(query, cancellationToken));

    public virtual ValueTask<IReadOnlyList<QueueSettings>> ListQueueSettingsAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListQueueSettingsAsync), [], () => Inner.ListQueueSettingsAsync(cancellationToken));

    public virtual ValueTask<DependencyEdges> GetDependencyEdgesAsync(Guid jobId, CancellationToken cancellationToken = default)
        => Call(nameof(GetDependencyEdgesAsync), [jobId], () => Inner.GetDependencyEdgesAsync(jobId, cancellationToken));

    public virtual ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(EnqueueWorkflowAsync), [workflow, now, transaction], () => Inner.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken));

    public virtual ValueTask<bool> MarkWorkflowCancelledAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(MarkWorkflowCancelledAsync), [workflowId, now], () => Inner.MarkWorkflowCancelledAsync(workflowId, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<WorkflowSnapshot>> ListWorkflowsAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListWorkflowsAsync), [], () => Inner.ListWorkflowsAsync(cancellationToken));

    public virtual ValueTask<IReadOnlyList<WorkflowSnapshot>> ListWorkflowsAsync(WorkflowListQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(ListWorkflowsAsync), [query], () => Inner.ListWorkflowsAsync(query, cancellationToken));

    public virtual ValueTask<WorkflowGraph?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => Call(nameof(GetWorkflowAsync), [workflowId], () => Inner.GetWorkflowAsync(workflowId, cancellationToken));

    public virtual ValueTask<int> PurgeTerminalAsync(TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken = default)
        => Call(nameof(PurgeTerminalAsync), [stateClass, terminalBefore, maxJobs], () => Inner.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken));

    public virtual ValueTask<ObserverClaim> ClaimObserverDeliveriesAsync(ObserverClaimRequest request, CancellationToken cancellationToken = default)
        => Call(nameof(ClaimObserverDeliveriesAsync), [request], () => Inner.ClaimObserverDeliveriesAsync(request, cancellationToken));

    public virtual ValueTask ReportObserverDeliveriesAsync(ObserverDeliveryReport report, CancellationToken cancellationToken = default)
        => Call(nameof(ReportObserverDeliveriesAsync), [report], () => Inner.ReportObserverDeliveriesAsync(report, cancellationToken));

    public virtual ValueTask<ObserverReportOutcome> TryReportObserverDeliveriesAsync(ObserverDeliveryReport report, CancellationToken cancellationToken = default)
        => Call(nameof(TryReportObserverDeliveriesAsync), [report], () => Inner.TryReportObserverDeliveriesAsync(report, cancellationToken));

    public virtual ValueTask<long> GetObserverCursorAsync(string observerId, CancellationToken cancellationToken = default)
        => Call(nameof(GetObserverCursorAsync), [observerId], () => Inner.GetObserverCursorAsync(observerId, cancellationToken));

    public virtual ValueTask<ObserverLag> GetObserverLagAsync(ObserverLagRequest request, CancellationToken cancellationToken = default)
        => Call(nameof(GetObserverLagAsync), [request], () => Inner.GetObserverLagAsync(request, cancellationToken));

    public virtual ValueTask<IReadOnlyList<ObserverDeadLetterRecord>> ListObserverDeadLettersAsync(string observerId, CancellationToken cancellationToken = default)
        => Call(nameof(ListObserverDeadLettersAsync), [observerId], () => Inner.ListObserverDeadLettersAsync(observerId, cancellationToken));

    public virtual ValueTask WritePumpStatusesAsync(IReadOnlyList<PumpStatus> statuses, DateTimeOffset reapBefore, int maxReap, CancellationToken cancellationToken = default)
        => Call(nameof(WritePumpStatusesAsync), [statuses, reapBefore, maxReap], () => Inner.WritePumpStatusesAsync(statuses, reapBefore, maxReap, cancellationToken));

    public virtual ValueTask<IReadOnlyList<PumpStatus>> ListPumpStatusesAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListPumpStatusesAsync), [], () => Inner.ListPumpStatusesAsync(cancellationToken));

    public virtual ValueTask<IReadOnlyList<PurgeWalkStatus>> ListPurgeWalksAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListPurgeWalksAsync), [], () => Inner.ListPurgeWalksAsync(cancellationToken));

    public virtual ValueTask<StateBlobPutResult> PutStateBlobAsync(Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(PutStateBlobAsync), [workflowId, address, content, transaction], () => Inner.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken));

    public virtual ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
        => Call(nameof(GetStateBlobAsync), [workflowId, address], () => Inner.GetStateBlobAsync(workflowId, address, cancellationToken));

    public virtual ValueTask<WorkflowEnqueueResult> StartRunAsync(WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state, IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(StartRunAsync), [workflow, now, stateAddress, state, attributes, budgets, summary, transaction], () => Inner.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
        => Call(nameof(FindRunsAsync), [key, value, after, limit], () => Inner.FindRunsAsync(key, value, after, limit, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => Call(nameof(GetRunAttributesAsync), [workflowId], () => Inner.GetRunAttributesAsync(workflowId, cancellationToken));

    public virtual ValueTask<WorkflowEnqueueResult> ContinueRunAsync(RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(ContinueRunAsync), [continuation, now, transaction], () => Inner.ContinueRunAsync(continuation, now, transaction, cancellationToken));

    public virtual ValueTask<SignalPostResult> PostSignalAsync(SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(PostSignalAsync), [signal, now, transaction], () => Inner.PostSignalAsync(signal, now, transaction, cancellationToken));

    public virtual ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(DecideAsync), [request, now], () => Inner.DecideAsync(request, now, cancellationToken));

    public virtual ValueTask<WaitDecision> HoldAsync(ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(HoldAsync), [request, now, transaction], () => Inner.HoldAsync(request, now, transaction, cancellationToken));

    public virtual ValueTask<SignalDenyResult> DenySignalAsync(Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(DenySignalAsync), [workflowId, slotId, signalId, now, transaction], () => Inner.DenySignalAsync(workflowId, slotId, signalId, now, transaction, cancellationToken));

    public virtual ValueTask<int> ExpireSignalsAsync(
        Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(
            nameof(ExpireSignalsAsync), [runId, waitKey, throughSequence, now, transaction],
            () => Inner.ExpireSignalsAsync(runId, waitKey, throughSequence, now, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
        => Call(nameof(FindControlHoldsAsync), [controlId, now, after, limit], () => Inner.FindControlHoldsAsync(controlId, now, after, limit, cancellationToken));

    public virtual ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => Call(nameof(ListSignalsAsync), [workflowId], () => Inner.ListSignalsAsync(workflowId, cancellationToken));

    public virtual ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
        => Call(nameof(ListRunSignalsAsync), [runId, waitKey], () => Inner.ListRunSignalsAsync(runId, waitKey, cancellationToken));

    public virtual ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => Call(nameof(ListHoldsAsync), [workflowId], () => Inner.ListHoldsAsync(workflowId, cancellationToken));

    public virtual ValueTask<ControlApplyResult> ApplyControlAsync(NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(ApplyControlAsync), [control, job, now, transaction], () => Inner.ApplyControlAsync(control, job, now, transaction, cancellationToken));

    public virtual ValueTask<ControlLiftResult> LiftControlAsync(Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(LiftControlAsync), [controlId, actor, job, now, transaction], () => Inner.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken));

    public virtual ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ReadControlsAsync), [], () => Inner.ReadControlsAsync(cancellationToken));

    public virtual ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ReadControlEpochAsync), [], () => Inner.ReadControlEpochAsync(cancellationToken));

    public virtual ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
        => Call(nameof(GetControlAsync), [controlId], () => Inner.GetControlAsync(controlId, cancellationToken));

    public virtual ValueTask<ControlWakeResult> WakeWhileActiveAsync(Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(WakeWhileActiveAsync), [controlId, jobId, actor, now], () => Inner.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken));

    public virtual ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(MarkWorkflowCancelledWhileActiveAsync), [controlId, workflowId, now], () => Inner.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken));

    public virtual ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(CancelJobWhileActiveAsync), [controlId, jobId, actor, now], () => Inner.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken));

    public virtual ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
        => Call(nameof(DeleteOrphanedControlsAsync), [], () => Inner.DeleteOrphanedControlsAsync(cancellationToken));

    public virtual ValueTask<GovernanceWriteResult> RecordDecisionAsync(GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(RecordDecisionAsync), [decision, now, transaction], () => Inner.RecordDecisionAsync(decision, now, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(AppendGovernanceRecordsAsync), [records, now, transaction], () => Inner.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(GovernanceRecordQuery query, CancellationToken cancellationToken = default)
        => Call(nameof(ListGovernanceRecordsAsync), [query], () => Inner.ListGovernanceRecordsAsync(query, cancellationToken));

    public virtual ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
        => Call(nameof(ListOpenDispatchesAsync), [executionId, after, limit], () => Inner.ListOpenDispatchesAsync(executionId, after, limit, cancellationToken));

    public virtual ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(PlaceGovernanceHoldAsync), [hold, now, transaction], () => Inner.PlaceGovernanceHoldAsync(hold, now, transaction, cancellationToken));

    public virtual ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(ReleaseGovernanceHoldAsync), [holdId, actor, now, transaction], () => Inner.ReleaseGovernanceHoldAsync(holdId, actor, now, transaction, cancellationToken));

    public virtual ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
        => Call(nameof(GetGovernanceHoldAsync), [holdId], () => Inner.GetGovernanceHoldAsync(holdId, cancellationToken));

    public virtual ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
        => Call(nameof(PurgeGovernanceRecordsAsync), [cutoff, maxRecords], () => Inner.PurgeGovernanceRecordsAsync(cutoff, maxRecords, cancellationToken));

    public virtual ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
        => Call(nameof(ClaimGovernanceExportAsync), [request], () => Inner.ClaimGovernanceExportAsync(request, cancellationToken));

    public virtual ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Call(nameof(ReportGovernanceExportAsync), [exporterId, workerId, exportedThrough, now], () => Inner.ReportGovernanceExportAsync(exporterId, workerId, exportedThrough, now, cancellationToken));

    public virtual ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
        => Call(nameof(ListGovernanceExportersAsync), [], () => Inner.ListGovernanceExportersAsync(cancellationToken));

    public virtual ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
        => Call(nameof(RemoveGovernanceExporterAsync), [exporterId], () => Inner.RemoveGovernanceExporterAsync(exporterId, cancellationToken));

    public virtual ValueTask<BudgetReserveResult> ReserveAsync(BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(ReserveAsync), [reservation, now, transaction], () => Inner.ReserveAsync(reservation, now, transaction, cancellationToken));

    public virtual ValueTask<BudgetCloseResult> SettleAsync(Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(SettleAsync), [reservationId, actual, transaction], () => Inner.SettleAsync(reservationId, actual, transaction, cancellationToken));

    public virtual ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(ReleaseAsync), [reservationId, transaction], () => Inner.ReleaseAsync(reservationId, transaction, cancellationToken));

    public virtual ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => Call(nameof(ReclaimAsync), [now, limit], () => Inner.ReclaimAsync(now, limit, cancellationToken));

    public virtual ValueTask<BudgetSetResult> SetBudgetAsync(NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => Call(nameof(SetBudgetAsync), [budget, job, now, transaction], () => Inner.SetBudgetAsync(budget, job, now, transaction, cancellationToken));

    public virtual ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
        => Call(nameof(GetBudgetsAsync), [budgetKeys], () => Inner.GetBudgetsAsync(budgetKeys, cancellationToken));
}
