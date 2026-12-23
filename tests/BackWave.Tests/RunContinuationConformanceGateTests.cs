using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the run continuation clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes from
/// the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class RunContinuationConformanceGateTests
{
    public enum Fault
    {
        None,
        CopiesNoState,
        StoresTheOutputElsewhere,
        IndexesNothing,
        LeavesTheSignalsBehind,
        MovesTheConsumedSignals,
        MovesTheExpiredSignals,
        ReversesTheSignals,
        DropsALatePost,
        LeavesTheBudgetsBehind,
        ForgetsAPurgedSegmentsDedupeKeys,
        KeepsTakenKeysPastTheRun,
        SetsTheBudgetOnTheOldSegment,
        ContinuesACancelledSegment,
        MarksTheNewSegmentWithTheOld,
        ContinuesASegmentTwice,
        ChecksTheCancelMarkerBeforeTheContinuation,
        TearsARejectedContinue,
        TearsAFaultedContinue,
        IgnoresTheCallersTransaction,
        ListsAMovedSignalInBothSegments,
        ExpiresOnlyInTheFirstSegment,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["writes"] = s => s.Clause_5_21_RunContinuation_AContinue_WritesTheSegmentItsStatesItsOutputAndItsRows(),
        ["signals"] = s => s.Clause_5_21_RunContinuation_MovesEveryUnconsumedSignalInOrder_AndAPostToTheOldSegmentReachesTheNewOne(),
        ["consumed"] = s => s.Clause_5_21_RunContinuation_MovesNoConsumedSignal_AndTheSlotThatTookOneReadsItBack(),
        ["expired"] = s => s.Clause_5_21_RunContinuation_LeavesAnExpiredSignalInTheOldSegment(),
        ["run signals"] = s => s.Clause_5_21_RunContinuation_ARunsSignalsOnAKey_ListOnceAfterAContinue_AndExpireInTheNewSegment(),
        ["budgets"] = s => s.Clause_5_21_RunContinuation_MovesTheRunsBudgets_SoAPurgeOfTheOldSegmentKeepsThem(),
        ["dedupe"] = s => s.Clause_5_21_RunContinuation_ADedupeKeyTakenInAPurgedSegment_IsStillAlreadyPresent(),
        ["taken-keys"] = s => s.Clause_5_21_RunContinuation_ARunsTakenDedupeKeys_AreDeletedWithItsLastSegment(),
        ["budget-set"] = s => s.Clause_5_21_RunContinuation_ABudgetSetOnTheOldSegment_IsSetOnTheRunsCurrentSegment(),
        ["once"] = s => s.Clause_5_21_RunContinuation_ACancelledSegmentDoesNotContinue_AndASegmentContinuesOnce(),
        ["per-segment"] = s => s.Clause_5_21_RunContinuation_AControlMarkIsPerSegment_ItRefusesTheContinue_AndAMarkAfterItLeavesTheNewSegmentUnmarked(),
        ["rejected"] = s => s.Clause_5_21_RunContinuation_ARejectedContinue_WritesNothing(),
        ["faulted"] = s => s.Clause_5_21_RunContinuation_AContinueInterruptedBeforeCommit_WritesNothing(),
        ["transaction"] = s => s.Clause_5_21_RunContinuation_AContinueCommitsAndRollsBackWithTheCallersTransaction(),
        ["audit"] = s => s.Clause_5_21_RunContinuation_TheAuditPurge_KeepsAnOldSegmentsDecision_WhileTheNewSegmentWaits(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.CopiesNoState, "writes" },
        { Fault.StoresTheOutputElsewhere, "writes" },
        { Fault.IndexesNothing, "writes" },
        { Fault.IndexesNothing, "audit" },
        { Fault.LeavesTheSignalsBehind, "signals" },
        { Fault.ReversesTheSignals, "signals" },
        { Fault.MovesTheConsumedSignals, "signals" },
        { Fault.MovesTheConsumedSignals, "consumed" },
        { Fault.MovesTheExpiredSignals, "expired" },
        { Fault.DropsALatePost, "signals" },
        { Fault.LeavesTheBudgetsBehind, "budgets" },
        { Fault.ForgetsAPurgedSegmentsDedupeKeys, "dedupe" },
        { Fault.KeepsTakenKeysPastTheRun, "taken-keys" },
        { Fault.SetsTheBudgetOnTheOldSegment, "budget-set" },
        { Fault.ContinuesACancelledSegment, "once" },
        { Fault.ContinuesACancelledSegment, "per-segment" },
        { Fault.MarksTheNewSegmentWithTheOld, "per-segment" },
        { Fault.ContinuesASegmentTwice, "once" },
        { Fault.ChecksTheCancelMarkerBeforeTheContinuation, "once" },
        { Fault.TearsARejectedContinue, "rejected" },
        { Fault.TearsAFaultedContinue, "faulted" },
        { Fault.IgnoresTheCallersTransaction, "transaction" },
        { Fault.ListsAMovedSignalInBothSegments, "run signals" },
        { Fault.ExpiresOnlyInTheFirstSegment, "run signals" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
        => await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](new PlantedSuite(fault)));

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

        await Clauses[clause](new WithoutRunContinuation(output));

        Assert.StartsWith("skipped: RunContinuation not declared", Assert.Single(output.Lines));
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutRunContinuation(new RecordingOutput(), ConformanceCapabilities.RunContinuation);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_21_RunContinuation_AContinue_WritesTheSegmentItsStatesItsOutputAndItsRows);

        Assert.Contains(nameof(IRunContinuationStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.GovernanceAudit);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_21_RunContinuation_AContinue_WritesTheSegmentItsStatesItsOutputAndItsRows);

        Assert.Contains("does not declare RunContinuation", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        private PlantedContinuationStore? _store;

        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.RunContinuation | ConformanceCapabilities.GovernanceAudit | ConformanceCapabilities.FaultInjection
               | ConformanceCapabilities.AgentControls;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedContinuationStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault);
            return ValueTask.FromResult<IJobStore>(_store);
        }

        protected override DbTransaction BeginTransaction(IJobStore store) => _store!.Memory.BeginTransaction();

        protected override ValueTask<IJobStore?> CreateFaultArmedStoreAsync(string failpoint)
            => ValueTask.FromResult<IJobStore?>(new PlantedContinuationStore(_store!.Memory, fault, armed: true));
    }

    private sealed class WithoutRunContinuation(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's run continuation with one planted fault. With <see cref="Fault.None"/> every call
    /// forwards unchanged. A fault the store cannot be made to commit is shown through the reads instead: the
    /// signals and budgets the continuation moved read back where a faulty store would have left them.
    /// </summary>
    private sealed class PlantedContinuationStore(InMemoryJobStore memory, Fault fault, bool armed = false)
        : DelegatingJobStore(memory), IJobStore, IRunContinuationStore, IRunIndexStore, IStateBlobStore, ISignalInboxStore, IBudgetStore, IGovernanceAuditStore,
            IAgentControlStore
    {
        private readonly Dictionary<Guid, (Guid RunId, Guid Segment, Guid[] Signals, string[] TakenKeys)> _continued = [];
        private readonly Dictionary<string, Guid> _runBudgets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> _setOnOldSegment = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _cancelled = [];
        private readonly Dictionary<Guid, (Guid Segment, InboxSignal[] Signals)> _movedWrongly = [];

        public InMemoryJobStore Memory => memory;

        public async ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
            RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (armed && fault != Fault.TearsAFaultedContinue)
            {
                throw new FaultInjectedException("run-continue");
            }
            var segment = continuation.Segment.WorkflowId;
            var signals = await memory.ListSignalsAsync(continuation.From, cancellationToken);
            var moving = signals.Where(s => s.ConsumedBy is null).Select(s => s.SignalId).ToArray();
            var taken = signals.Where(s => s.ConsumedBy is not null).ToArray();
            var expired = signals.Where(s => s.ConsumedBy is null && s.ExpiresAt <= now).ToArray();
            WorkflowEnqueueResult result;
            switch (fault)
            {
                case Fault.CopiesNoState:
                    result = await memory.ContinueRunAsync(continuation with { States = [] }, now, transaction, cancellationToken);
                    break;
                case Fault.StoresTheOutputElsewhere:
                    var elsewhere = continuation.OutputAddress.ToArray();
                    elsewhere[0] ^= 0xFF;
                    result = await memory.ContinueRunAsync(continuation with { OutputAddress = elsewhere }, now, transaction, cancellationToken);
                    break;
                case Fault.IndexesNothing:
                    result = await memory.EnqueueWorkflowAsync(continuation.Segment, now, cancellationToken: cancellationToken);
                    await memory.PutStateBlobAsync(segment, continuation.OutputAddress, continuation.Output, cancellationToken: cancellationToken);
                    foreach (var address in continuation.States)
                    {
                        var state = await memory.GetStateBlobAsync(continuation.From, address, cancellationToken);
                        await memory.PutStateBlobAsync(segment, address, state!.Value, cancellationToken: cancellationToken);
                    }
                    break;
                case Fault.IgnoresTheCallersTransaction:
                    result = await memory.ContinueRunAsync(continuation, now, cancellationToken: cancellationToken);
                    break;
                case Fault.TearsARejectedContinue:
                    try
                    {
                        result = await memory.ContinueRunAsync(continuation, now, transaction, cancellationToken);
                    }
                    catch (ArgumentException)
                    {
                        await memory.StartRunAsync(
                            continuation.Segment with { IsAppend = false, Members = [.. continuation.Segment.Members.Take(1)] }, now, continuation.OutputAddress,
                            continuation.Output, [.. continuation.Attributes, new(RunAttribute.RunKey, continuation.RunId.ToString("D"))],
                            cancellationToken: cancellationToken);
                        throw;
                    }
                    break;
                default:
                    result = await memory.ContinueRunAsync(continuation, now, transaction, cancellationToken);
                    break;
            }
            if (result == WorkflowEnqueueResult.Ok)
            {
                _continued[continuation.From] = (continuation.RunId, segment, moving, [.. taken.Select(s => s.DedupeKey)]);
                if (fault == Fault.MovesTheConsumedSignals)
                {
                    _movedWrongly[continuation.From] = (segment, taken);
                }
                if (fault == Fault.MovesTheExpiredSignals)
                {
                    _movedWrongly[continuation.From] = (segment, expired);
                }
            }
            if (fault == Fault.ContinuesACancelledSegment && result == WorkflowEnqueueResult.WorkflowCancelled)
            {
                return WorkflowEnqueueResult.Ok;
            }
            if (fault == Fault.ChecksTheCancelMarkerBeforeTheContinuation && result == WorkflowEnqueueResult.DuplicateWorkflow
                && _cancelled.Contains(continuation.From))
            {
                return WorkflowEnqueueResult.WorkflowCancelled;
            }
            if (fault == Fault.ContinuesASegmentTwice && result == WorkflowEnqueueResult.DuplicateWorkflow
                && await memory.GetWorkflowAsync(segment, cancellationToken) is null)
            {
                return await memory.StartRunAsync(
                    continuation.Segment, now, continuation.OutputAddress, continuation.Output,
                    [.. continuation.Attributes, new(RunAttribute.RunKey, continuation.RunId.ToString("D"))], cancellationToken: cancellationToken);
            }
            if (armed)
            {
                throw new FaultInjectedException("run-continue");
            }
            return result;
        }

        public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
        {
            var signals = await memory.ListSignalsAsync(workflowId, cancellationToken);
            if (fault == Fault.LeavesTheSignalsBehind)
            {
                if (_continued.TryGetValue(workflowId, out var left))
                {
                    var moved = await memory.ListSignalsAsync(left.Segment, cancellationToken);
                    return [.. signals, .. moved.Where(s => left.Signals.Contains(s.SignalId)).Select(s => s with { WorkflowId = workflowId })];
                }
                if (_continued.Values.FirstOrDefault(c => c.Segment == workflowId) is { Signals: { } gone })
                {
                    return [.. signals.Where(s => !gone.Contains(s.SignalId))];
                }
            }
            if (_movedWrongly.TryGetValue(workflowId, out var movedAway))
            {
                return [.. signals.Where(s => movedAway.Signals.All(m => m.SignalId != s.SignalId))];
            }
            if (_movedWrongly.Values.FirstOrDefault(m => m.Segment == workflowId) is { Signals: { } arrived })
            {
                return [.. arrived.Select(s => s with { WorkflowId = workflowId }), .. signals];
            }
            if (fault == Fault.ReversesTheSignals && _continued.Values.FirstOrDefault(c => c.Segment == workflowId) is { Signals: { } reversed })
            {
                return [.. signals.Where(s => reversed.Contains(s.SignalId)).Reverse(), .. signals.Where(s => !reversed.Contains(s.SignalId))];
            }
            return signals;
        }

        public async ValueTask<SignalPostResult> PostSignalAsync(
            SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.DropsALatePost && _continued.ContainsKey(signal.WorkflowId))
            {
                return SignalPostResult.Posted;
            }
            if (fault == Fault.ForgetsAPurgedSegmentsDedupeKeys)
            {
                foreach (var (from, continued) in _continued)
                {
                    if (continued.TakenKeys.Contains(signal.DedupeKey) && await memory.GetWorkflowAsync(from, cancellationToken) is null)
                    {
                        return SignalPostResult.Posted;
                    }
                }
            }
            if (fault == Fault.KeepsTakenKeysPastTheRun)
            {
                foreach (var continued in _continued.Values.Where(c => c.RunId == signal.RunId && c.TakenKeys.Contains(signal.DedupeKey)))
                {
                    if (await memory.GetWorkflowAsync(continued.Segment, cancellationToken) is null)
                    {
                        return SignalPostResult.Conflict;
                    }
                }
            }
            return await memory.PostSignalAsync(signal, now, transaction, cancellationToken);
        }

        public new async ValueTask<bool> MarkWorkflowCancelledAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            _cancelled.Add(workflowId);
            return await memory.MarkWorkflowCancelledAsync(workflowId, now, cancellationToken);
        }

        public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var marked = await memory.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);
            if (marked == ControlCancelResult.Cancelled)
            {
                _cancelled.Add(workflowId);
                if (fault == Fault.MarksTheNewSegmentWithTheOld && _continued.TryGetValue(workflowId, out var next))
                {
                    await memory.MarkWorkflowCancelledAsync(next.Segment, now, cancellationToken);
                }
            }
            return marked;
        }

        public ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default) => memory.ReadControlsAsync(cancellationToken);

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => memory.ReadControlEpochAsync(cancellationToken);

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => memory.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => memory.DeleteOrphanedControlsAsync(cancellationToken);

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            foreach (var budget in budgets ?? [])
            {
                _runBudgets[budget.BudgetKey] = workflow.WorkflowId;
            }
            return await memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
        {
            var rows = await memory.GetBudgetsAsync(budgetKeys, cancellationToken);
            var leftBehind = fault switch
            {
                Fault.LeavesTheBudgetsBehind => _runBudgets,
                Fault.SetsTheBudgetOnTheOldSegment => _setOnOldSegment,
                _ => null,
            };
            if (leftBehind is null)
            {
                return rows;
            }
            var left = new List<BudgetRow>();
            foreach (var row in rows)
            {
                if (leftBehind.TryGetValue(row.BudgetKey, out var from) && _continued.ContainsKey(from))
                {
                    if (await memory.GetWorkflowAsync(from, cancellationToken) is not null)
                    {
                        left.Add(row with { WorkflowId = from });
                    }
                    continue;
                }
                left.Add(row);
            }
            return left;
        }

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
            => memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => memory.GetStateBlobAsync(workflowId, address, cancellationToken);

        public ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.DecideAsync(request, now, cancellationToken);

        public ValueTask<WaitDecision> HoldAsync(
            ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.HoldAsync(request, now, transaction, cancellationToken);

        public ValueTask<SignalDenyResult> DenySignalAsync(
            Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.DenySignalAsync(workflowId, slotId, signalId, now, transaction, cancellationToken);

        public async ValueTask<int> ExpireSignalsAsync(
            Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            if (fault == Fault.ExpiresOnlyInTheFirstSegment
                && !(await memory.ListSignalsAsync(runId, cancellationToken)).Any(s => s.WaitKey == waitKey && s.ConsumedBy is null && s.Sequence <= throughSequence))
            {
                return 0;
            }
            return await memory.ExpireSignalsAsync(runId, waitKey, throughSequence, now, transaction, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
        {
            var listed = await memory.ListRunSignalsAsync(runId, waitKey, cancellationToken);
            if (fault == Fault.ListsAMovedSignalInBothSegments && _continued.TryGetValue(runId, out var continued))
            {
                return [.. listed, .. listed.Where(s => continued.Signals.Contains(s.SignalId)).Select(s => s with { WorkflowId = runId })];
            }
            return listed;
        }

        public ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
            Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindControlHoldsAsync(controlId, now, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.ListHoldsAsync(workflowId, cancellationToken);

        public ValueTask<BudgetReserveResult> ReserveAsync(
            BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.ReserveAsync(reservation, now, transaction, cancellationToken);

        public ValueTask<BudgetCloseResult> SettleAsync(
            Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.SettleAsync(reservationId, actual, transaction, cancellationToken);

        public ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.ReleaseAsync(reservationId, transaction, cancellationToken);

        public ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => memory.ReclaimAsync(now, limit, cancellationToken);

        public async ValueTask<BudgetSetResult> SetBudgetAsync(
            NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.SetsTheBudgetOnTheOldSegment && budget.WorkflowId is { } from && _continued.ContainsKey(from))
            {
                if ((await memory.GetBudgetsAsync([budget.BudgetKey], cancellationToken)).Count > 0)
                {
                    return BudgetSetResult.Conflict;
                }
                _setOnOldSegment[budget.BudgetKey] = from;
            }
            return await memory.SetBudgetAsync(budget, job, now, transaction, cancellationToken);
        }

        public ValueTask<GovernanceWriteResult> RecordDecisionAsync(
            GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.RecordDecisionAsync(decision, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
            IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(GovernanceRecordQuery query, CancellationToken cancellationToken = default)
            => memory.ListGovernanceRecordsAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
            Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
            => memory.ListOpenDispatchesAsync(executionId, after, limit, cancellationToken);

        public ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
            GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PlaceGovernanceHoldAsync(hold, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
            Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.ReleaseGovernanceHoldAsync(holdId, actor, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
            => memory.GetGovernanceHoldAsync(holdId, cancellationToken);

        public ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
            => memory.PurgeGovernanceRecordsAsync(cutoff, maxRecords, cancellationToken);

        public ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
            => memory.ClaimGovernanceExportAsync(request, cancellationToken);

        public ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
            string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.ReportGovernanceExportAsync(exporterId, workerId, exportedThrough, now, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
            => memory.ListGovernanceExportersAsync(cancellationToken);

        public ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
            => memory.RemoveGovernanceExporterAsync(exporterId, cancellationToken);
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
