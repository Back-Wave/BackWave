using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the agent controls clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes
/// from the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class AgentControlsConformanceGateTests
{
    public enum Fault
    {
        None,
        ApplyLeavesTheEpoch,
        ReappliesARepeat,
        LiftLeavesTheEpoch,
        DropsTheJob,
        IgnoresTheCallersTransaction,
        CascadesWithThePurge,
        IgnoresTheScopeKind,
        KeysARunControlOnTheWorkflow,
        RacesTheEpoch,
        EnqueuesTheJobOfARepeatLift,
        DropsTheChildRun,
        IgnoresTheChildRunInTheContent,
        AcceptsTheChildRunOfAnyScope,
        MatchesTheChildRunWithPlainEquality,
        ConflictsOnTheChildRunWithPlainInequality,
        WakesAfterTheLift,
        CancelsAfterTheLift,
        MarksAfterTheLift,
        ForgetsAMarkAfterTheLift,
        DeletesAnExecutionRowByItsJobAlone,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["epoch"] = s => s.Clause_5_18_AgentControls_AnApply_MovesTheEpoch_AndTheRowRecordsIt(),
        ["repeat"] = s => s.Clause_5_18_AgentControls_ARepeatIsAlreadyPresent_AndOtherContentConflicts(),
        ["lift"] = s => s.Clause_5_18_AgentControls_ALift_MovesTheEpoch_AndOnlyOnce(),
        ["job and transaction"] = s => s.Clause_5_18_AgentControls_TheApplysJob_AndTheCallersTransaction_CommitWithTheRow(),
        ["orphans"] = s => s.Clause_5_18_AgentControls_RowsOutliveTheirRun_UntilTheCleanupDeletesTheOrphans(),
        ["indexed run"] = s => s.Clause_5_18_AgentControls_TheCleanup_KeepsAnExecutionRowOfAnIndexedRun_BeforeItsJobExists(),
        ["concurrent"] = s => s.Clause_5_18_AgentControls_ConcurrentApplies_EachGetTheirOwnEpoch(),
        ["child run"] = s => s.Clause_5_18_AgentControls_AnExecutionControl_KeepsItsChildRun_AndNoOtherScopeNamesOne(),
        ["wake"] = s => s.Clause_5_18_AgentControls_AWake_MovesAWaitingJob_OnlyWhileItsControlIsActive(),
        ["cancel"] = s => s.Clause_5_18_AgentControls_ACancel_MarksAndCancels_OnlyWhileItsControlIsActive(),
        ["mark before the lift"] = s => s.Clause_5_18_AgentControls_AMarkBeforeTheLift_StillReadsAsCancelledAfterIt(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.ApplyLeavesTheEpoch, "epoch" },
        { Fault.ReappliesARepeat, "repeat" },
        { Fault.LiftLeavesTheEpoch, "lift" },
        { Fault.DropsTheJob, "job and transaction" },
        { Fault.IgnoresTheCallersTransaction, "job and transaction" },
        { Fault.CascadesWithThePurge, "orphans" },
        { Fault.IgnoresTheScopeKind, "orphans" },
        { Fault.KeysARunControlOnTheWorkflow, "orphans" },
        { Fault.DeletesAnExecutionRowByItsJobAlone, "indexed run" },
        { Fault.RacesTheEpoch, "concurrent" },
        { Fault.DropsTheJob, "lift" },
        { Fault.EnqueuesTheJobOfARepeatLift, "lift" },
        { Fault.DropsTheChildRun, "child run" },
        { Fault.IgnoresTheChildRunInTheContent, "child run" },
        { Fault.AcceptsTheChildRunOfAnyScope, "child run" },
        { Fault.MatchesTheChildRunWithPlainEquality, "repeat" },
        { Fault.ConflictsOnTheChildRunWithPlainInequality, "child run" },
        { Fault.WakesAfterTheLift, "wake" },
        { Fault.CancelsAfterTheLift, "cancel" },
        { Fault.MarksAfterTheLift, "cancel" },
        { Fault.ForgetsAMarkAfterTheLift, "mark before the lift" },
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

        await Clauses[clause](new WithoutAgentControls(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: AgentControls not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutAgentControls(new RecordingOutput(), ConformanceCapabilities.AgentControls);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_18_AgentControls_AnApply_MovesTheEpoch_AndTheRowRecordsIt);

        Assert.Contains(nameof(IAgentControlStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_18_AgentControls_AnApply_MovesTheEpoch_AndTheRowRecordsIt);

        Assert.Contains("does not declare AgentControls", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.AgentControls;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedControlStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));

        protected override DbTransaction BeginTransaction(IJobStore store) => ((PlantedControlStore)store).Memory.BeginTransaction();
    }

    private sealed class WithoutAgentControls(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's controls with one planted fault. With <see cref="Fault.None"/> every call forwards
    /// unchanged. A fault that loses an epoch move or a row hides it from the reads.
    /// </summary>
    private sealed class PlantedControlStore(InMemoryJobStore memory, Fault fault) : DelegatingJobStore(memory), IJobStore, IAgentControlStore, IRunIndexStore
    {
        private readonly HashSet<Guid> _hidden = [];
        private readonly Dictionary<Guid, long> _racedEpochs = [];
        private readonly TaskCompletionSource _twoRacersRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _racersThatRead;
        private long _lostEpochs;

        public InMemoryJobStore Memory => memory;

        public async ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.DropsTheJob:
                    return await memory.ApplyControlAsync(control, null, now, transaction, cancellationToken);
                case Fault.IgnoresTheCallersTransaction:
                    return await memory.ApplyControlAsync(control, job, now, cancellationToken: cancellationToken);
                case Fault.DropsTheChildRun or Fault.IgnoresTheChildRunInTheContent:
                    var stored = await memory.GetControlAsync(control.ControlId, cancellationToken);
                    return await memory.ApplyControlAsync(
                        control with { ChildRunId = fault == Fault.DropsTheChildRun ? null : stored?.ChildRunId ?? control.ChildRunId }, job, now, transaction,
                        cancellationToken);
                case Fault.MatchesTheChildRunWithPlainEquality:
                    var matched = await memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);
                    return matched == ControlApplyResult.AlreadyPresent && control.ChildRunId is null
                        ? ControlApplyResult.Conflict
                        : matched;
                case Fault.ConflictsOnTheChildRunWithPlainInequality
                    when await memory.GetControlAsync(control.ControlId, cancellationToken) is { } row && (row.ChildRunId is null || control.ChildRunId is null):
                    return await memory.ApplyControlAsync(control with { ChildRunId = row.ChildRunId }, job, now, transaction, cancellationToken);
                case Fault.AcceptsTheChildRunOfAnyScope when control is not { ScopeKind: ControlScopeKind.Level, ScopeKey: "execution" }:
                    return await memory.ApplyControlAsync(control with { ChildRunId = null }, job, now, transaction, cancellationToken);
                case Fault.RacesTheEpoch:
                    var seen = await memory.ReadControlEpochAsync(cancellationToken);
                    if (Interlocked.Increment(ref _racersThatRead) >= 2)
                    {
                        _twoRacersRead.TrySetResult();
                    }
                    await _twoRacersRead.Task.WaitAsync(cancellationToken);
                    var raced = await memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);
                    lock (_hidden)
                    {
                        _racedEpochs[control.ControlId] = seen + 1;
                    }
                    return raced;
            }
            var applied = await memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);
            switch (fault, applied)
            {
                case (Fault.ApplyLeavesTheEpoch, ControlApplyResult.Applied):
                    Interlocked.Increment(ref _lostEpochs);
                    break;
                case (Fault.ReappliesARepeat, not ControlApplyResult.Applied):
                    if (job is not null)
                    {
                        await memory.EnqueueAsync(job, now, cancellationToken: cancellationToken);
                    }
                    return ControlApplyResult.Applied;
            }
            return applied;
        }

        public async ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var lifted = fault switch
            {
                Fault.DropsTheJob => await memory.LiftControlAsync(controlId, actor, null, now, transaction, cancellationToken),
                Fault.IgnoresTheCallersTransaction => await memory.LiftControlAsync(controlId, actor, job, now, cancellationToken: cancellationToken),
                _ => await memory.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken),
            };
            switch (fault, lifted)
            {
                case (Fault.LiftLeavesTheEpoch, ControlLiftResult.Lifted):
                    Interlocked.Increment(ref _lostEpochs);
                    break;
                case (Fault.EnqueuesTheJobOfARepeatLift, ControlLiftResult.AlreadyLifted) when job is not null:
                    await memory.EnqueueAsync(job, now, cancellationToken: cancellationToken);
                    break;
            }
            return lifted;
        }

        public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
        {
            var read = await memory.ReadControlsAsync(cancellationToken);
            lock (_hidden)
            {
                var active = read.Active.Where(c => !_hidden.Contains(c.ControlId))
                    .Select(c => _racedEpochs.TryGetValue(c.ControlId, out var raced) ? c with { Epoch = raced } : c)
                    .ToList();
                var epoch = _racedEpochs.Count > 0 ? _racedEpochs.Values.Max() : read.Epoch - Interlocked.Read(ref _lostEpochs);
                return new ControlSet(epoch, active);
            }
        }

        public async ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default)
            => (await ReadControlsAsync(cancellationToken)).Epoch;

        public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => memory.GetControlAsync(controlId, cancellationToken);

        public async ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => fault == Fault.WakesAfterTheLift
                ? await memory.RescheduleAsync(jobId, now, actor, now, cancellationToken: cancellationToken) == RescheduleResult.Rescheduled
                    ? ControlWakeResult.Woken
                    : ControlWakeResult.NotWaiting
                : await memory.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => fault switch
            {
                Fault.MarksAfterTheLift
                    => await memory.MarkWorkflowCancelledAsync(workflowId, now, cancellationToken) ? ControlCancelResult.Cancelled : ControlCancelResult.NotCancellable,
                Fault.ForgetsAMarkAfterTheLift when await memory.GetControlAsync(controlId, cancellationToken) is not { LiftedAt: null }
                    => ControlCancelResult.ControlEnded,
                _ => await memory.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken),
            };

        public async ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => fault == Fault.CancelsAfterTheLift
                ? await memory.CancelJobAsync(jobId, actor, now, cancellationToken) == CancelResult.NotCancellable
                    ? ControlCancelResult.NotCancellable
                    : ControlCancelResult.Cancelled
                : await memory.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public async ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
        {
            var deleted = await memory.DeleteOrphanedControlsAsync(cancellationToken);
            if (fault is not (Fault.IgnoresTheScopeKind or Fault.KeysARunControlOnTheWorkflow or Fault.DeletesAnExecutionRowByItsJobAlone))
            {
                return deleted;
            }
            var kind = fault == Fault.IgnoresTheScopeKind ? ControlScopeKind.Attribute : ControlScopeKind.Level;
            foreach (var control in (await memory.ReadControlsAsync(cancellationToken)).Active)
            {
                var gone = fault == Fault.DeletesAnExecutionRowByItsJobAlone
                    ? control is { ScopeKind: ControlScopeKind.Level, ScopeKey: "execution" } && Guid.TryParse(control.ScopeValue, out var jobId)
                        && await memory.GetJobAsync(jobId, cancellationToken) is null
                    : control.ScopeKind == kind && control.ScopeKey == "run" && Guid.TryParse(control.ScopeValue, out var id)
                        && await memory.GetWorkflowAsync(id, cancellationToken) is null;
                if (gone && HideOnce(control.ControlId))
                {
                    deleted++;
                }
            }
            return deleted;
        }

        async ValueTask<int> IJobStore.PurgeTerminalAsync(
            TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken)
        {
            var purged = await memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
            if (fault == Fault.CascadesWithThePurge)
            {
                await memory.DeleteOrphanedControlsAsync(cancellationToken);
            }
            return purged;
        }

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);

        private bool HideOnce(Guid controlId)
        {
            lock (_hidden)
            {
                return _hidden.Add(controlId);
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
