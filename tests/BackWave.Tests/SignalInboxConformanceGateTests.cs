using System.Data;
using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the signal inbox clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes
/// from the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class SignalInboxConformanceGateTests
{
    public enum Fault
    {
        None,
        NeverClaims,
        ClaimsAgainOnEveryCall,
        DedupesByKeyOnly,
        IgnoresTheCap,
        PostsToAnEndedRun,
        HoldsAfterTheCancelMark,
        DoesNotWake,
        TimesOutEarly,
        CountsALateSignal,
        ClaimsAnExpiredSignal,
        DecidesForASlotThatIsNotLeased,
        ClaimsForACancelRequestedSlot,
        KeepsRowsAfterPurge,
        KeepsHoldsAfterPurge,
        DeletesRowsWhileTheRunWaits,
        IgnoresTheCallersTransaction,
        WakesOnlyTheHoldsItSawAtTheCall,
        RacesConcurrentClaims,
        AcceptsAnOversizedPayload,
        ForgetsATimeout,
        TimesOutACancelRequestedSlot,
        WakesOnARepeatOfAConsumedSignal,
        AuditsTheWake,
        CountsAnExpiredSignalTowardTheCap,
        KeysTheRunOnTheWorkflow,
        FailsTheCommitOfARepeatInOneTransaction,
        DedupesAnExpiredSignal,
        HoldsAgainOnEveryCall,
        AcceptsAWaitReasonForAControlHold,
        ReturnsAnEarlierClaimForAHold,
        KeepsAnEarlierTimeoutOnTheHoldingSlot,
        KeepsAnEarlierClaimOnTheHoldingSlot,
        HoldsForASlotThatIsNotLeased,
        HoldsForAnotherAttempt,
        HoldsPastTheLease,
        WakesAControlHold,
        FindsHoldsOfEveryControl,
        FindsAHoldWhoseSuccessorIsDue,
        HoldsWithoutALiveSuccessor,
        IgnoresTheCallersTransactionForAHold,
        IgnoresTheScanCursor,
        HoldsForACancelRequestedSlot,
        PurgesTheEndedMembersOfAHeldRun,
        KeepsAnEarlierSuccessorDue,
        KeepsAnEarlierSuccessorDueOnAWait,
        DeniesNothing,
        ReadsBackADeniedClaim,
        MovesADeniedClaim,
        DeniesAnotherSlotsClaim,
        DeniesForASlotThatIsNotLeased,
        IgnoresTheCallersTransactionForADenial,
        CountsADeniedSignalTowardTheCap,
        ClaimsADeniedSignalForAnotherSlot,
        ExpiresNothing,
        ExpiresAClaimedSignal,
        ExpiresEveryKey,
        ExpiresTheKeyInEveryRun,
        MovesAnEarlierExpiry,
        IgnoresTheCallersTransactionForAnExpiry,
        ExpiresPastItsSequence,
        ExpiresADeniedSignal,
        WakesAHeldWaitOnExpiry,
        ListsOneWorkflowOfTheRun,
        ListsAnotherRunsSignal,
        ListsEveryKeyOfTheRun,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["early signal"] = s => s.Clause_5_17_SignalInbox_AnEarlySignal_IsClaimedWhenTheSlotDecides(),
        ["keyed by slot"] = s => s.Clause_5_17_SignalInbox_ADecision_IsKeyedByTheSlot_AndReadBackOnEveryCall(),
        ["dedupe"] = s => s.Clause_5_17_SignalInbox_ARepeatIsAlreadyPresent_AndAChangedPayloadConflicts(),
        ["cap"] = s => s.Clause_5_17_SignalInbox_ThePendingSignalPastTheCap_IsInboxFull(),
        ["ended run"] = s => s.Clause_5_17_SignalInbox_AnEndedRun_TakesNoSignalAndNoHold(),
        ["expired cap"] = s => s.Clause_5_17_SignalInbox_AnExpiredSignal_DoesNotCountTowardTheCap(),
        ["per run"] = s => s.Clause_5_17_SignalInbox_DedupeAndTheCap_SpanEveryWorkflowOfTheRun(),
        ["wake"] = s => s.Clause_5_17_SignalInbox_APost_WakesTheWaitingSuccessor_AndARepeatWakesOnlyWhileItsSignalIsPending(),
        ["deadline"] = s => s.Clause_5_17_SignalInbox_TheDeadline_TimesOutAtItNotBefore_AndCountsOnlySignalsReceivedByIt(),
        ["timeout"] = s => s.Clause_5_17_SignalInbox_ATimeout_IsReadBackOnEveryCall_EvenAfterAQualifyingSignalLands(),
        ["expiry"] = s => s.Clause_5_17_SignalInbox_AnExpiredSignal_IsNeverClaimed(),
        ["expired dedupe"] = s => s.Clause_5_17_SignalInbox_AnExpiredSignalNoSlotTook_IsAbsentForDedupe(),
        ["live slot"] = s => s.Clause_5_17_SignalInbox_ASlotThatIsNotLeased_DecidesNothing_AndOneWithAPendingCancel_EndsTheRun(),
        ["purge"] = s => s.Clause_5_17_SignalInbox_AWaitingRun_KeepsItsRowsUntilItsLastMemberIsPurged(),
        ["caller transaction"] = s => s.Clause_5_17_SignalInbox_APostCommitsAndRollsBackWithTheCallersTransaction(),
        ["repeat in a transaction"] = s => s.Clause_5_17_SignalInbox_ARepeatInTheSameCallersTransaction_IsAlreadyPresent_AndCommits(),
        ["racing decision"] = s => s.Clause_5_17_SignalInbox_APostOpenInACallerTransaction_NeverLosesTheWakeOfARacingDecision(),
        ["concurrent claims"] = s => s.Clause_5_17_SignalInbox_ConcurrentDecisions_ClaimASignalOnce(),
        ["bounds"] = s => s.Clause_5_17_SignalInbox_APayloadOrKeyOverItsBound_IsRejected(),
        ["control hold"] = s => s.Clause_5_17_SignalInbox_AControlHold_AppendsItsSuccessor_AndIsReadBackOnEveryCall(),
        ["decided control hold"] = s => s.Clause_5_17_SignalInbox_AControlHold_PassesTheSlotsEarlierClaimOrTimeoutToItsSuccessor(),
        ["live control hold"] = s => s.Clause_5_17_SignalInbox_AControlHold_HoldsOnlyALiveSlot(),
        ["no wake of a control hold"] = s => s.Clause_5_17_SignalInbox_APost_NeverWakesAControlHold(HoldReason.Quarantined),
        ["no wake of a budget hold"] = s => s.Clause_5_17_SignalInbox_APost_NeverWakesAControlHold(HoldReason.BudgetExhausted),
        ["control hold scan"] = s => s.Clause_5_17_SignalInbox_ControlHolds_AreFoundByTheirControl_WhileTheirSuccessorWaits(),
        ["held purge"] = s => s.Clause_5_17_SignalInbox_AHeldRun_KeepsEveryRowThroughAPurge(),
        ["control hold transaction"] = s => s.Clause_5_17_SignalInbox_AControlHoldCommitsAndRollsBackWithTheCallersTransaction(),
        ["earlier successor"] = s => s.Clause_5_17_SignalInbox_AHold_MovesTheSuccessorAnEarlierAttemptAppended_ToTheHoldsDueTime(),
        ["denial"] = s => s.Clause_5_17_SignalInbox_ADeniedSignal_StaysClaimed_AndTheSlotDecidesAgain(),
        ["live denial"] = s => s.Clause_5_17_SignalInbox_ADenial_NeedsALiveSlotAndItsOwnClaim(),
        ["denial transaction"] = s => s.Clause_5_17_SignalInbox_ADenialCommitsAndRollsBackWithTheCallersTransaction(),
        ["denial cap"] = s => s.Clause_5_17_SignalInbox_ADeniedSignal_DoesNotCountTowardTheCap(),
        ["denial stays"] = s => s.Clause_5_17_SignalInbox_ADeniedSignal_IsNeverClaimedByAnotherSlot(),
        ["denial hold"] = s => s.Clause_5_17_SignalInbox_AHoldAfterADenial_PassesTheConsumedClaim_NotTheDeniedOne(),
        ["expiry of a key"] = s => s.Clause_5_17_SignalInbox_AnExpiry_EndsOnlyTheUnclaimedSignalsOfItsRunOnItsKey(),
        ["expiry transaction"] = s => s.Clause_5_17_SignalInbox_AnExpiryCommitsAndRollsBackWithTheCallersTransaction(),
        ["run signals"] = s => s.Clause_5_17_SignalInbox_ARunsSignalsOnAKey_AreListedFromEveryWorkflowOfTheRun_InSequenceOrder(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.NeverClaims, "early signal" },
        { Fault.ClaimsAgainOnEveryCall, "keyed by slot" },
        { Fault.DedupesByKeyOnly, "dedupe" },
        { Fault.IgnoresTheCap, "cap" },
        { Fault.PostsToAnEndedRun, "ended run" },
        { Fault.HoldsAfterTheCancelMark, "ended run" },
        { Fault.DoesNotWake, "wake" },
        { Fault.TimesOutEarly, "deadline" },
        { Fault.CountsALateSignal, "deadline" },
        { Fault.ClaimsAnExpiredSignal, "expiry" },
        { Fault.DecidesForASlotThatIsNotLeased, "live slot" },
        { Fault.ClaimsForACancelRequestedSlot, "live slot" },
        { Fault.KeepsRowsAfterPurge, "purge" },
        { Fault.KeepsHoldsAfterPurge, "purge" },
        { Fault.DeletesRowsWhileTheRunWaits, "purge" },
        { Fault.IgnoresTheCallersTransaction, "caller transaction" },
        { Fault.WakesOnlyTheHoldsItSawAtTheCall, "racing decision" },
        { Fault.RacesConcurrentClaims, "concurrent claims" },
        { Fault.AcceptsAnOversizedPayload, "bounds" },
        { Fault.ForgetsATimeout, "timeout" },
        { Fault.TimesOutACancelRequestedSlot, "live slot" },
        { Fault.WakesOnARepeatOfAConsumedSignal, "wake" },
        { Fault.AuditsTheWake, "wake" },
        { Fault.CountsAnExpiredSignalTowardTheCap, "expired cap" },
        { Fault.KeysTheRunOnTheWorkflow, "per run" },
        { Fault.FailsTheCommitOfARepeatInOneTransaction, "repeat in a transaction" },
        { Fault.DedupesAnExpiredSignal, "expired dedupe" },
        { Fault.HoldsAgainOnEveryCall, "control hold" },
        { Fault.AcceptsAWaitReasonForAControlHold, "control hold" },
        { Fault.ReturnsAnEarlierClaimForAHold, "decided control hold" },
        { Fault.ReturnsAnEarlierClaimForAHold, "live control hold" },
        { Fault.KeepsAnEarlierTimeoutOnTheHoldingSlot, "decided control hold" },
        { Fault.KeepsAnEarlierClaimOnTheHoldingSlot, "decided control hold" },
        { Fault.KeepsAnEarlierClaimOnTheHoldingSlot, "control hold transaction" },
        { Fault.HoldsForASlotThatIsNotLeased, "live control hold" },
        { Fault.HoldsForAnotherAttempt, "live control hold" },
        { Fault.HoldsPastTheLease, "live control hold" },
        { Fault.WakesAControlHold, "no wake of a control hold" },
        { Fault.FindsHoldsOfEveryControl, "control hold scan" },
        { Fault.FindsAHoldWhoseSuccessorIsDue, "control hold scan" },
        { Fault.HoldsWithoutALiveSuccessor, "held purge" },
        { Fault.IgnoresTheCallersTransactionForAHold, "control hold transaction" },
        { Fault.IgnoresTheScanCursor, "control hold scan" },
        { Fault.HoldsForACancelRequestedSlot, "live control hold" },
        { Fault.PurgesTheEndedMembersOfAHeldRun, "held purge" },
        { Fault.DeletesRowsWhileTheRunWaits, "held purge" },
        { Fault.KeepsAnEarlierSuccessorDue, "earlier successor" },
        { Fault.KeepsAnEarlierSuccessorDueOnAWait, "earlier successor" },
        { Fault.DeniesNothing, "denial" },
        { Fault.ReadsBackADeniedClaim, "denial" },
        { Fault.MovesADeniedClaim, "denial hold" },
        { Fault.DeniesAnotherSlotsClaim, "live denial" },
        { Fault.DeniesForASlotThatIsNotLeased, "live denial" },
        { Fault.IgnoresTheCallersTransactionForADenial, "denial transaction" },
        { Fault.CountsADeniedSignalTowardTheCap, "denial cap" },
        { Fault.ClaimsADeniedSignalForAnotherSlot, "denial stays" },
        { Fault.ExpiresNothing, "expiry of a key" },
        { Fault.ExpiresAClaimedSignal, "expiry of a key" },
        { Fault.ExpiresEveryKey, "expiry of a key" },
        { Fault.ExpiresTheKeyInEveryRun, "expiry of a key" },
        { Fault.MovesAnEarlierExpiry, "expiry of a key" },
        { Fault.IgnoresTheCallersTransactionForAnExpiry, "expiry transaction" },
        { Fault.ExpiresPastItsSequence, "expiry of a key" },
        { Fault.ExpiresADeniedSignal, "expiry of a key" },
        { Fault.WakesAHeldWaitOnExpiry, "expiry of a key" },
        { Fault.ListsOneWorkflowOfTheRun, "run signals" },
        { Fault.ListsAnotherRunsSignal, "run signals" },
        { Fault.ListsEveryKeyOfTheRun, "run signals" },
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

        await Clauses[clause](new WithoutSignalInbox(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: SignalInbox not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutSignalInbox(new RecordingOutput(), ConformanceCapabilities.SignalInbox);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_17_SignalInbox_AnEarlySignal_IsClaimedWhenTheSlotDecides);

        Assert.Contains(nameof(ISignalInboxStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_17_SignalInbox_AnEarlySignal_IsClaimedWhenTheSlotDecides);

        Assert.Contains("does not declare SignalInbox", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.SignalInbox;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            var bounds = fault switch
            {
                Fault.IgnoresTheCap => StoreBounds.Default with { MaxPendingSignalsPerRun = 1_000 },
                Fault.AcceptsAnOversizedPayload => StoreBounds.Default with { MaxSignalPayloadBytes = 1 << 20 },
                _ => StoreBounds.Default,
            };
            return ValueTask.FromResult<IJobStore>(new PlantedInboxStore(new InMemoryJobStore(bounds, historyPolicy), fault));
        }

        protected override DbTransaction BeginTransaction(IJobStore store)
            => new PlantedTransaction(((PlantedInboxStore)store).Memory.BeginTransaction());
    }

    private sealed class WithoutSignalInbox(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>A caller transaction over an In-Memory one that runs the planted store's deferred work after it commits.</summary>
    private sealed class PlantedTransaction(InMemoryTransaction inner) : DbTransaction
    {
        public InMemoryTransaction Inner => inner;

        public List<Func<Task>> BeforeCommit { get; } = [];

        public List<Func<Task>> AfterCommit { get; } = [];

        public override IsolationLevel IsolationLevel => inner.IsolationLevel;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
            foreach (var action in BeforeCommit)
            {
                action().GetAwaiter().GetResult();
            }
            inner.Commit();
            foreach (var action in AfterCommit)
            {
                action().GetAwaiter().GetResult();
            }
        }

        public override void Rollback() => inner.Rollback();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// The In-Memory store's signal inbox with one planted fault. With <see cref="Fault.None"/> every call
    /// forwards to the In-Memory store unchanged. Signals and holds a fault invents live in a shadow list that
    /// the reads add to the store's own rows.
    /// </summary>
    private sealed class PlantedInboxStore(InMemoryJobStore memory, Fault fault) : DelegatingJobStore(memory), IJobStore, ISignalInboxStore
    {
        private readonly List<InboxSignal> _shadowSignals = [];
        private readonly List<RunHold> _shadowHolds = [];
        private readonly Dictionary<Guid, Guid> _claimsKeptBySuccessor = [];
        private readonly Dictionary<Guid, Guid> _deniedClaimsMovedTo = [];
        private readonly Dictionary<Guid, IReadOnlyList<InboxSignal>> _lastSeen = [];
        private readonly Dictionary<Guid, IReadOnlyList<RunHold>> _lastSeenHolds = [];
        private readonly HashSet<(DbTransaction, string)> _postedInTransaction = [];
        private readonly HashSet<Guid> _workflowIds = [];
        private readonly List<(Guid WorkflowId, Guid Successor)> _controlHoldSuccessors = [];
        private readonly HashSet<Guid> _timedOut = [];
        private readonly HashSet<Guid> _signalWorkflows = [];
        private readonly Dictionary<Guid, DateTimeOffset?> _expiryShown = [];
        private bool _purged;
        private readonly TaskCompletionSource _twoRacersRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _racersThatRead;
        private readonly TaskCompletionSource _racerDecided = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public InMemoryJobStore Memory => memory;

        StoreBounds IJobStore.Bounds => StoreBounds.Default;

        public async ValueTask<SignalPostResult> PostSignalAsync(
            SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var inner = (transaction as PlantedTransaction)?.Inner ?? transaction;
            lock (_shadowSignals)
            {
                _signalWorkflows.Add(signal.WorkflowId);
            }
            switch (fault)
            {
                case Fault.KeysTheRunOnTheWorkflow:
                    return await memory.PostSignalAsync(signal with { RunId = signal.WorkflowId }, now, inner, cancellationToken);
                case Fault.CountsADeniedSignalTowardTheCap:
                    var held = (await memory.ListSignalsAsync(signal.WorkflowId, cancellationToken))
                        .Count(s => s.ConsumedBy is null || s.Disposition == SignalDisposition.Denied);
                    return held >= StoreBounds.Default.MaxPendingSignalsPerRun
                        ? SignalPostResult.InboxFull
                        : await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                case Fault.CountsAnExpiredSignalTowardTheCap:
                    var unconsumed = (await memory.ListSignalsAsync(signal.WorkflowId, cancellationToken)).Count(s => s.ConsumedBy is null);
                    return unconsumed >= StoreBounds.Default.MaxPendingSignalsPerRun
                        ? SignalPostResult.InboxFull
                        : await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                case Fault.WakesOnARepeatOfAConsumedSignal or Fault.AuditsTheWake:
                    var repeated = await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                    if ((fault, repeated) is (Fault.WakesOnARepeatOfAConsumedSignal, SignalPostResult.AlreadyPresent)
                        or (Fault.AuditsTheWake, SignalPostResult.Posted or SignalPostResult.AlreadyPresent))
                    {
                        foreach (var (_, successor, due) in await DueTimesAsync(signal.WorkflowId, cancellationToken))
                        {
                            if (fault == Fault.AuditsTheWake ? due == now : due > now)
                            {
                                await memory.RescheduleAsync(successor, now, "planted-fault", now, cancellationToken: cancellationToken);
                            }
                        }
                    }
                    return repeated;
                case Fault.FailsTheCommitOfARepeatInOneTransaction when transaction is PlantedTransaction planted:
                    if (!_postedInTransaction.Add((planted, signal.DedupeKey)))
                    {
                        planted.AfterCommit.Add(() => throw new InvalidOperationException("The post now returns Posted, not AlreadyPresent."));
                    }
                    break;
                case Fault.DedupesAnExpiredSignal:
                    var expired = (await memory.ListSignalsAsync(signal.WorkflowId, cancellationToken))
                        .Any(s => s.DedupeKey == signal.DedupeKey && s.ConsumedBy is null && s.ExpiresAt <= now);
                    return expired ? SignalPostResult.AlreadyPresent : await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                case Fault.DedupesByKeyOnly:
                    var same = (await memory.ListSignalsAsync(signal.WorkflowId, cancellationToken)).Any(s => s.DedupeKey == signal.DedupeKey);
                    return same ? SignalPostResult.AlreadyPresent : await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                case Fault.PostsToAnEndedRun:
                    var posted = await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                    if (posted == SignalPostResult.RunEnded && await memory.GetWorkflowAsync(signal.WorkflowId, cancellationToken) is not null)
                    {
                        lock (_shadowSignals)
                        {
                            _shadowSignals.Add(Invented(signal, now));
                        }
                        return SignalPostResult.Posted;
                    }
                    return posted;
                case Fault.DoesNotWake:
                    var before = await DueTimesAsync(signal.WorkflowId, cancellationToken);
                    var result = await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                    await RestoreAsync(before, now, cancellationToken);
                    return result;
                case Fault.IgnoresTheCallersTransaction:
                    return await memory.PostSignalAsync(signal, now, cancellationToken: cancellationToken);
                case Fault.WakesAControlHold:
                    var woke = await memory.PostSignalAsync(signal, now, inner, cancellationToken);
                    foreach (var (_, successor) in _controlHoldSuccessors.Where(h => h.WorkflowId == signal.WorkflowId))
                    {
                        await memory.RescheduleAsync(successor, now, "planted-fault", now, cancellationToken: cancellationToken);
                    }
                    return woke;
                case Fault.WakesOnlyTheHoldsItSawAtTheCall when transaction is PlantedTransaction planted:
                    var seen = (await memory.ListHoldsAsync(signal.WorkflowId, cancellationToken)).Select(h => h.DecidingSlotId).ToHashSet();
                    planted.BeforeCommit.Add(() => _racerDecided.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken));
                    planted.AfterCommit.Add(async () =>
                    {
                        var unseen = (await DueTimesAsync(signal.WorkflowId, cancellationToken)).Where(d => !seen.Contains(d.Slot)).ToList();
                        await memory.PostSignalAsync(signal, now, cancellationToken: cancellationToken);
                        await RestoreAsync(unseen, now, cancellationToken);
                    });
                    return SignalPostResult.Posted;
            }
            return await memory.PostSignalAsync(signal, now, inner, cancellationToken);
        }

        public async ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var pending = (await memory.ListSignalsAsync(request.WorkflowId, cancellationToken))
                .FirstOrDefault(s => s.ConsumedBy is null && s.WaitKey == request.WaitKey);
            switch (fault)
            {
                case Fault.NeverClaims when pending is not null:
                    return await HoldAsync(request, now, cancellationToken);
                case Fault.TimesOutEarly when request.Deadline is { } early && now >= early.AddMinutes(-1):
                    return new WaitDecision.TimedOut();
                case Fault.TimesOutACancelRequestedSlot when request.Deadline is { } passed && now >= passed
                    && await memory.GetJobAsync(request.SlotId, cancellationToken) is { CancelRequested: true }:
                    return new WaitDecision.TimedOut();
                case Fault.RacesConcurrentClaims:
                    if (Interlocked.Increment(ref _racersThatRead) >= 2)
                    {
                        _twoRacersRead.TrySetResult();
                    }
                    await _twoRacersRead.Task.WaitAsync(cancellationToken);
                    break;
                case Fault.ClaimsADeniedSignalForAnotherSlot when (await memory.ListSignalsAsync(request.WorkflowId, cancellationToken))
                    .FirstOrDefault(s => s.Disposition == SignalDisposition.Denied && s.ConsumedBy != request.SlotId) is { } othersDenial:
                    return new WaitDecision.Claimed(othersDenial with { ConsumedBy = request.SlotId, Disposition = SignalDisposition.Consumed });
                case Fault.KeepsAnEarlierSuccessorDueOnAWait when await memory.GetJobAsync(request.Successor.JobId, cancellationToken) is { } earlier:
                    var kept = await memory.DecideAsync(request, now, cancellationToken);
                    await memory.RescheduleAsync(earlier.JobId, earlier.DueTime, "planted-fault", now, cancellationToken: cancellationToken);
                    return kept;
            }

            var decided = await memory.DecideAsync(request, now, cancellationToken);
            if (fault == Fault.WakesOnlyTheHoldsItSawAtTheCall)
            {
                _racerDecided.TrySetResult();
            }
            if (decided is WaitDecision.TimedOut)
            {
                lock (_shadowSignals)
                {
                    _timedOut.Add(request.SlotId);
                }
            }
            if (fault == Fault.ReadsBackADeniedClaim && await DeniedClaimAsync(request.WorkflowId, request.SlotId, cancellationToken) is { } denied)
            {
                return new WaitDecision.Claimed(denied);
            }
            var slot = await memory.GetJobAsync(request.SlotId, cancellationToken);
            return (fault, decided) switch
            {
                (Fault.HoldsAfterTheCancelMark, WaitDecision.RunEnded) => Shadow(request, now),
                (Fault.DecidesForASlotThatIsNotLeased, WaitDecision.NotLive) => Shadow(request, now),
                (Fault.ClaimsAgainOnEveryCall, WaitDecision.Claimed) when pending is not null
                    => new WaitDecision.Claimed(pending with { ConsumedBy = request.SlotId }),
                (Fault.CountsALateSignal, WaitDecision.TimedOut) when pending is not null => new WaitDecision.Claimed(pending),
                (Fault.ClaimsAnExpiredSignal, WaitDecision.Held) when pending is { ExpiresAt: not null } => new WaitDecision.Claimed(pending),
                (Fault.ClaimsForACancelRequestedSlot, WaitDecision.RunEnded) when pending is not null && slot is { CancelRequested: true }
                    => new WaitDecision.Claimed(pending),
                (Fault.ForgetsATimeout, WaitDecision.TimedOut) when pending is not null && pending.ReceivedAt <= request.Deadline
                    => new WaitDecision.Claimed(pending),
                (Fault.RacesConcurrentClaims, WaitDecision.Held) when pending is not null => new WaitDecision.Claimed(pending with { ConsumedBy = request.SlotId }),
                _ => decided,
            };
        }

        public async ValueTask<WaitDecision> HoldAsync(
            ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var inner = (transaction as PlantedTransaction)?.Inner ?? transaction;
            lock (_shadowSignals)
            {
                _workflowIds.Add(request.WorkflowId);
            }
            switch (fault)
            {
                case Fault.MovesADeniedClaim when await DeniedClaimAsync(request.WorkflowId, request.SlotId, cancellationToken) is { } denied:
                    var moved = await memory.HoldAsync(request, now, inner, cancellationToken);
                    lock (_shadowSignals)
                    {
                        _deniedClaimsMovedTo[denied.SignalId] = request.Successor.JobId;
                        _claimsKeptBySuccessor[request.Successor.JobId] = request.SlotId;
                    }
                    return moved;
                case Fault.AcceptsAWaitReasonForAControlHold when request.Reason == HoldReason.Wait:
                    return await memory.HoldAsync(request with { Reason = HoldReason.Paused }, now, inner, cancellationToken);
                case Fault.ReturnsAnEarlierClaimForAHold
                    when (await memory.ListSignalsAsync(request.WorkflowId, cancellationToken))
                        .FirstOrDefault(s => s.ConsumedBy == request.SlotId && s.Disposition == SignalDisposition.Consumed) is { } claim:
                    return new WaitDecision.Claimed(claim);
                case Fault.KeepsAnEarlierClaimOnTheHoldingSlot:
                    lock (_shadowSignals)
                    {
                        _claimsKeptBySuccessor[request.Successor.JobId] = request.SlotId;
                    }
                    break;
                case Fault.HoldsForAnotherAttempt when await memory.GetJobAsync(request.SlotId, cancellationToken) is { } leased:
                    return await memory.HoldAsync(request with { Attempt = leased.Attempt }, now, inner, cancellationToken);
                case Fault.HoldsPastTheLease
                    when await memory.GetJobAsync(request.SlotId, cancellationToken) is { LeaseExpiry: { } expiry } && expiry <= now:
                    return await memory.HoldAsync(request, expiry.AddTicks(-1), inner, cancellationToken);
                case Fault.KeepsAnEarlierTimeoutOnTheHoldingSlot when _timedOut.Contains(request.SlotId):
                    await memory.EnqueueWorkflowAsync(
                        new WorkflowDefinition { WorkflowId = request.WorkflowId, Members = [request.Successor], IsAppend = true }, now,
                        cancellationToken: cancellationToken);
                    return Shadow(request, now);
                case Fault.HoldsAgainOnEveryCall or Fault.HoldsForASlotThatIsNotLeased or Fault.HoldsForACancelRequestedSlot:
                    var decided = await memory.HoldAsync(request, now, inner, cancellationToken);
                    return (fault, decided) switch
                    {
                        (Fault.HoldsAgainOnEveryCall, WaitDecision.Held { Hold: var earlier }) when earlier.ControlId != request.ControlId
                            => Shadow(request, now),
                        (Fault.HoldsForASlotThatIsNotLeased, WaitDecision.NotLive) => Shadow(request, now),
                        (Fault.HoldsForACancelRequestedSlot, WaitDecision.RunEnded)
                            when await memory.GetJobAsync(request.SlotId, cancellationToken) is { CancelRequested: true }
                            => Shadow(request, now),
                        _ => decided,
                    };
                case Fault.WakesAControlHold:
                    var held = await memory.HoldAsync(request, now, inner, cancellationToken);
                    lock (_shadowSignals)
                    {
                        _controlHoldSuccessors.Add((request.WorkflowId, request.Successor.JobId));
                    }
                    return held;
                case Fault.HoldsWithoutALiveSuccessor:
                    var cancelled = await memory.HoldAsync(request, now, inner, cancellationToken);
                    await memory.CancelJobAsync(request.Successor.JobId, "planted-fault", now, cancellationToken);
                    return cancelled;
                case Fault.IgnoresTheCallersTransactionForAHold:
                    return await memory.HoldAsync(request, now, cancellationToken: cancellationToken);
                case Fault.KeepsAnEarlierSuccessorDue when await memory.GetJobAsync(request.Successor.JobId, cancellationToken) is { } earlier:
                    var kept = await memory.HoldAsync(request, now, inner, cancellationToken);
                    await memory.RescheduleAsync(earlier.JobId, earlier.DueTime, "planted-fault", now, cancellationToken: cancellationToken);
                    return kept;
            }
            return await memory.HoldAsync(request, now, inner, cancellationToken);
        }

        public async ValueTask<SignalDenyResult> DenySignalAsync(
            Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            var inner = (transaction as PlantedTransaction)?.Inner ?? transaction;
            if (fault == Fault.DeniesNothing)
            {
                var claimed = (await memory.ListSignalsAsync(workflowId, cancellationToken))
                    .Any(s => s.SignalId == signalId && s.ConsumedBy == slotId);
                return claimed ? SignalDenyResult.Denied : await memory.DenySignalAsync(workflowId, slotId, signalId, now, inner, cancellationToken);
            }
            if (fault == Fault.IgnoresTheCallersTransactionForADenial)
            {
                return await memory.DenySignalAsync(workflowId, slotId, signalId, now, cancellationToken: cancellationToken);
            }
            var result = await memory.DenySignalAsync(workflowId, slotId, signalId, now, inner, cancellationToken);
            return (fault, result) switch
            {
                (Fault.DeniesAnotherSlotsClaim, SignalDenyResult.NotClaimed) or (Fault.DeniesForASlotThatIsNotLeased, SignalDenyResult.NotLive)
                    => SignalDenyResult.Denied,
                _ => result,
            };
        }

        public async ValueTask<int> ExpireSignalsAsync(
            Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            var inner = (transaction as PlantedTransaction)?.Inner ?? transaction;
            var stored = await StoredSignalsAsync(cancellationToken);
            var ofKey = stored.Where(s => s.RunId == runId && s.WaitKey == waitKey && s.Sequence <= throughSequence).ToList();
            switch (fault)
            {
                case Fault.ExpiresNothing:
                    return ofKey.Count(s => s.ConsumedBy is null && (s.ExpiresAt is not { } expiry || expiry > now));
                case Fault.IgnoresTheCallersTransactionForAnExpiry:
                    return await memory.ExpireSignalsAsync(runId, waitKey, throughSequence, now, cancellationToken: cancellationToken);
                case Fault.ExpiresPastItsSequence:
                    return await memory.ExpireSignalsAsync(runId, waitKey, long.MaxValue, now, inner, cancellationToken);
                case Fault.ExpiresEveryKey:
                    var expired = 0;
                    foreach (var key in stored.Where(s => s.RunId == runId).Select(s => s.WaitKey).Distinct())
                    {
                        expired += await memory.ExpireSignalsAsync(runId, key, throughSequence, now, inner, cancellationToken);
                    }
                    return expired;
                case Fault.ExpiresTheKeyInEveryRun:
                    var inEveryRun = 0;
                    foreach (var run in stored.Where(s => s.WaitKey == waitKey).Select(s => s.RunId).Distinct())
                    {
                        inEveryRun += await memory.ExpireSignalsAsync(run, waitKey, throughSequence, now, inner, cancellationToken);
                    }
                    return inEveryRun;
                case Fault.WakesAHeldWaitOnExpiry:
                    foreach (var workflowId in stored.Where(s => s.RunId == runId).Select(s => s.WorkflowId).Distinct())
                    {
                        foreach (var (_, successor, _) in await DueTimesAsync(workflowId, cancellationToken))
                        {
                            await memory.RescheduleAsync(successor, now, "planted-fault", now, cancellationToken: cancellationToken);
                        }
                    }
                    break;
            }
            lock (_shadowSignals)
            {
                foreach (var signal in ofKey)
                {
                    if (fault == Fault.ExpiresAClaimedSignal && signal.ConsumedBy is not null
                        || fault == Fault.ExpiresADeniedSignal && signal.Disposition == SignalDisposition.Denied
                        || fault == Fault.MovesAnEarlierExpiry && signal.ExpiresAt <= now)
                    {
                        _expiryShown[signal.SignalId] = now;
                    }
                }
            }
            return await memory.ExpireSignalsAsync(runId, waitKey, throughSequence, now, inner, cancellationToken);
        }

        /// <summary>Every signal stored in a workflow that a post named, in sequence order.</summary>
        private async ValueTask<List<InboxSignal>> StoredSignalsAsync(CancellationToken cancellationToken)
        {
            List<Guid> workflowIds;
            lock (_shadowSignals)
            {
                workflowIds = [.. _signalWorkflows];
            }
            var stored = new List<InboxSignal>();
            foreach (var workflowId in workflowIds)
            {
                stored.AddRange(await memory.ListSignalsAsync(workflowId, cancellationToken));
            }
            return [.. stored.OrderBy(s => s.Sequence)];
        }

        public async ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default)
        {
            var listed = await memory.ListRunSignalsAsync(runId, waitKey, cancellationToken);
            return fault switch
            {
                Fault.ListsEveryKeyOfTheRun => [.. (await StoredSignalsAsync(cancellationToken)).Where(s => s.RunId == runId)],
                Fault.ListsOneWorkflowOfTheRun when listed.Count > 0 => [.. listed.Where(s => s.WorkflowId == listed[0].WorkflowId)],
                Fault.ListsAnotherRunsSignal => [.. (await StoredSignalsAsync(cancellationToken))
                    .Where(s => listed.Any(mine => mine.WorkflowId == s.WorkflowId))],
                _ => listed,
            };
        }

        private async ValueTask<InboxSignal?> DeniedClaimAsync(Guid workflowId, Guid slotId, CancellationToken cancellationToken)
            => (await memory.ListSignalsAsync(workflowId, cancellationToken))
                .FirstOrDefault(s => s.ConsumedBy == slotId && s.Disposition == SignalDisposition.Denied);

        public async ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
            Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default)
        {
            if (fault is Fault.IgnoresTheScanCursor)
            {
                return await memory.FindControlHoldsAsync(controlId, now, null, limit, cancellationToken);
            }
            if (fault is not (Fault.FindsHoldsOfEveryControl or Fault.FindsAHoldWhoseSuccessorIsDue))
            {
                return await memory.FindControlHoldsAsync(controlId, now, after, limit, cancellationToken);
            }
            var found = new List<RunHold>();
            List<Guid> workflowIds;
            lock (_shadowSignals)
            {
                workflowIds = [.. _workflowIds];
            }
            foreach (var workflowId in workflowIds)
            {
                foreach (var hold in await memory.ListHoldsAsync(workflowId, cancellationToken))
                {
                    var successor = await memory.GetJobAsync(hold.SuccessorJobId, cancellationToken);
                    if (hold.Reason != HoldReason.Wait && (after is not { } last || hold.DecidingSlotId.CompareTo(last) > 0)
                        && (fault != Fault.FindsAHoldWhoseSuccessorIsDue || hold.ControlId == controlId)
                        && (fault != Fault.FindsHoldsOfEveryControl || successor?.DueTime > now))
                    {
                        found.Add(hold);
                    }
                }
            }
            return [.. found.OrderBy(h => h.DecidingSlotId).Take(limit)];
        }

        public async ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default)
        {
            var signals = await memory.ListSignalsAsync(workflowId, cancellationToken);
            lock (_shadowSignals)
            {
                if (fault == Fault.DeletesRowsWhileTheRunWaits && _purged)
                {
                    return [];
                }
                if (fault == Fault.KeepsRowsAfterPurge)
                {
                    if (signals.Count > 0)
                    {
                        _lastSeen[workflowId] = signals;
                    }
                    else if (_lastSeen.TryGetValue(workflowId, out var kept))
                    {
                        return kept;
                    }
                }
                if (fault is Fault.KeepsAnEarlierClaimOnTheHoldingSlot or Fault.MovesADeniedClaim)
                {
                    signals = [.. signals.Select(s =>
                        _deniedClaimsMovedTo.TryGetValue(s.SignalId, out var successor) ? s with { ConsumedBy = successor }
                        : s.ConsumedBy is { } by && _claimsKeptBySuccessor.TryGetValue(by, out var slot) ? s with { ConsumedBy = slot }
                        : s)];
                }
                signals = [.. signals.Select(s => _expiryShown.TryGetValue(s.SignalId, out var shown) ? s with { ExpiresAt = shown } : s)];
                return [.. signals, .. _shadowSignals.Where(s => s.WorkflowId == workflowId)];
            }
        }

        public async ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default)
        {
            var holds = await memory.ListHoldsAsync(workflowId, cancellationToken);
            lock (_shadowSignals)
            {
                if (fault == Fault.KeepsHoldsAfterPurge)
                {
                    if (holds.Count > 0)
                    {
                        _lastSeenHolds[workflowId] = holds;
                    }
                    else if (_lastSeenHolds.TryGetValue(workflowId, out var kept))
                    {
                        return kept;
                    }
                }
                return [.. holds, .. _shadowHolds.Where(h => h.WorkflowId == workflowId)];
            }
        }

        async ValueTask<WorkflowGraph?> IJobStore.GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            var graph = await memory.GetWorkflowAsync(workflowId, cancellationToken);
            return fault == Fault.PurgesTheEndedMembersOfAHeldRun && _purged && graph is not null
                ? graph with { Members = [.. graph.Members.Where(m => !m.State.IsTerminal())] }
                : graph;
        }

        ValueTask<int> IJobStore.PurgeTerminalAsync(
            TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken)
        {
            _purged = true;
            return memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
        }

        private async ValueTask<WaitDecision> HoldAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await memory.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = request.WorkflowId, Members = [request.Successor], IsAppend = true }, now,
                cancellationToken: cancellationToken);
            return Shadow(request, now);
        }

        private WaitDecision.Held Shadow(ControlHoldRequest request, DateTimeOffset now)
        {
            var hold = new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = request.Reason,
                ControlId = request.ControlId,
                DecidedAt = now,
            };
            lock (_shadowSignals)
            {
                _shadowHolds.Add(hold);
            }
            return new WaitDecision.Held(hold);
        }

        private WaitDecision.Held Shadow(WaitRequest request, DateTimeOffset now)
        {
            var hold = new RunHold
            {
                WorkflowId = request.WorkflowId,
                DecidingSlotId = request.SlotId,
                SuccessorJobId = request.Successor.JobId,
                Reason = HoldReason.Wait,
                WaitKey = request.WaitKey,
                Deadline = request.Deadline,
                DecidedAt = now,
            };
            lock (_shadowSignals)
            {
                _shadowHolds.Add(hold);
            }
            return new WaitDecision.Held(hold);
        }

        private async ValueTask<List<(Guid Slot, Guid Successor, DateTimeOffset Due)>> DueTimesAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            var due = new List<(Guid, Guid, DateTimeOffset)>();
            foreach (var hold in await memory.ListHoldsAsync(workflowId, cancellationToken))
            {
                if (await memory.GetJobAsync(hold.SuccessorJobId, cancellationToken) is { } successor)
                {
                    due.Add((hold.DecidingSlotId, hold.SuccessorJobId, successor.DueTime));
                }
            }
            return due;
        }

        private async ValueTask RestoreAsync(IEnumerable<(Guid Slot, Guid Successor, DateTimeOffset Due)> dueTimes, DateTimeOffset now, CancellationToken cancellationToken)
        {
            foreach (var (_, successor, due) in dueTimes)
            {
                await memory.RescheduleAsync(successor, due, "planted-fault", now, cancellationToken: cancellationToken);
            }
        }

        private static InboxSignal Invented(SignalPost signal, DateTimeOffset now) => new()
        {
            Sequence = long.MaxValue,
            RunId = signal.RunId,
            WorkflowId = signal.WorkflowId,
            SignalId = signal.SignalId,
            WaitKey = signal.WaitKey,
            DedupeKey = signal.DedupeKey,
            PayloadHash = ReadOnlyMemory<byte>.Empty,
            Payload = signal.Payload,
            ReceivedAt = now,
        };
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
