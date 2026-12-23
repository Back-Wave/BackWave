using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the budgets clauses can fail. Each planted fault breaks one guarantee of an otherwise correct store
/// and must turn its clause red; the same store with no fault passes every clause, so each red comes from the
/// planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class BudgetsConformanceGateTests
{
    public enum Fault
    {
        None,
        RacesTheSum,
        ReservesWithNoBoundOnAHardBudget,
        CountsTheLiveBoundsOnASoftBudget,
        DeniesAtTheLimit,
        WrapsTheSum,
        InsertsTheLinesThatFit,
        CreatesTheAbsentBudgetsOnADenial,
        DeniesInTheGivenLineOrder,
        SettlesTwice,
        CapsTheActualAtTheBound,
        SettlesNoActualAtZero,
        ReleaseChargesTheBound,
        IgnoresTheReclaimCorrection,
        ReclaimsALiveAttempt,
        ReclaimIgnoresTheLeaseExpiry,
        IgnoresTheReclaimLimit,
        IgnoresTheAttemptNumber,
        IgnoresTheLeaseExpiry,
        ChecksTheIdBeforeTheAttempt,
        ReservesARepeatAgain,
        ChargesOnlyTheFirstLine,
        PurgesEveryBudget,
        KeepsRunBudgetsAfterThePurge,
        KeepsTheReservationsOfAPurgedRun,
        PurgeDropsTheReservedBounds,
        DropsTheDecision,
        RecordsTheDecisionOfADenial,
        IgnoresTheEpoch,
        AcceptsAMismatchedDecision,
        IgnoresTheCallersTransaction,
        SettleIgnoresTheCallersTransaction,
        RecordsOnlyTheDecisionInATransaction,
        IgnoresADecisionTheTransactionRecorded,
        DropsTheJob,
        EnqueuesTheJobOfAnUnchangedSet,
        ResetsConsumedOnAChange,
        ChangesOnAConflict,
        SwallowsInvalidTerms,
        TakesTheLinesTermsForAnExistingBudget,
        SetsABudgetOfAMissingWorkflow,
        CreatesAnAbsentBudgetOfAnotherRun,
        StartsARunWithoutItsBudgets,
        WritesTheBudgetsOfARejectedStart,
        IgnoresTheApprovalUse,
        IgnoresAnOpenApprovalUse,
        WrapsTheConsumed,
        LowersAStoppedConsumed,
        WrapsTheReserved,
        SweepsTheBudgetsOfALiveJob,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["race"] = s => s.Clause_5_20_Budgets_ConcurrentReservations_NeverTakeAHardBudgetPastItsLimit(),
        ["modes"] = s => s.Clause_5_20_Budgets_AHardBudgetNeedsABound_AndASoftBudgetDeniesOnlyOnceSpent(),
        ["all or nothing"] = s => s.Clause_5_20_Budgets_AReservationReservesOnEveryBudgetOrOnNone(),
        ["settle"] = s => s.Clause_5_20_Budgets_ASettleChargesOnce_AndAReleaseChargesNothing(),
        ["reclaim"] = s => s.Clause_5_20_Budgets_TheReclaimChargesADeadAttemptAtItsBound_AndALateSettleCorrectsIt(),
        ["live attempt"] = s => s.Clause_5_20_Budgets_OnlyTheLiveAttemptReserves_AndARepeatReservesNothingNew(),
        ["child run"] = s => s.Clause_5_20_Budgets_AChildRunsReservation_ChargesItsAncestorRunsBudget(),
        ["purge"] = s => s.Clause_5_20_Budgets_ThePurgeOfARun_DeletesItsRunBudgetsAndReservations_AndKeepsTheRest(),
        ["decision"] = s => s.Clause_5_20_Budgets_AFundedDecision_IsRecordedWithTheReservation_OrNotAtAll(),
        ["approval"] = s => s.Clause_5_20_Budgets_AFundedDecision_UsesItsApprovalForOneActionOnly(),
        ["transaction"] = s => s.Clause_5_20_Budgets_WritesCommitAndRollBackWithTheCallersTransaction(),
        ["set"] = s => s.Clause_5_20_Budgets_ASetCreatesOrChangesABudget_KeepsItsSpend_AndEnqueuesItsJobOnlyThen(),
        ["terms"] = s => s.Clause_5_20_Budgets_ALineCreatesAnAbsentBudgetFromItsTerms_AndInvalidTermsWriteNothing(),
        ["start"] = s => s.Clause_5_20_Budgets_ARunsOwnBudgets_AreCreatedWithItsStart(),
        ["overflow"] = s => s.Clause_5_20_Budgets_ConsumedAndReservedStopAtTheLargestValue_SoNoSumWrapsOpen(),
        ["standalone"] = s => s.Clause_5_20_Budgets_AJobOutsideAnyWorkflow_KeepsItsBudgetsAndReservationsUntilItsPurge(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.RacesTheSum, "race" },
        { Fault.ReservesWithNoBoundOnAHardBudget, "modes" },
        { Fault.CountsTheLiveBoundsOnASoftBudget, "modes" },
        { Fault.DeniesAtTheLimit, "modes" },
        { Fault.WrapsTheSum, "modes" },
        { Fault.InsertsTheLinesThatFit, "all or nothing" },
        { Fault.CreatesTheAbsentBudgetsOnADenial, "all or nothing" },
        { Fault.DeniesInTheGivenLineOrder, "all or nothing" },
        { Fault.SettlesTwice, "settle" },
        { Fault.CapsTheActualAtTheBound, "settle" },
        { Fault.SettlesNoActualAtZero, "settle" },
        { Fault.ReleaseChargesTheBound, "settle" },
        { Fault.IgnoresTheReclaimCorrection, "reclaim" },
        { Fault.ReclaimsALiveAttempt, "reclaim" },
        { Fault.ReclaimIgnoresTheLeaseExpiry, "reclaim" },
        { Fault.IgnoresTheReclaimLimit, "reclaim" },
        { Fault.IgnoresTheAttemptNumber, "live attempt" },
        { Fault.IgnoresTheLeaseExpiry, "live attempt" },
        { Fault.ChecksTheIdBeforeTheAttempt, "live attempt" },
        { Fault.ReservesARepeatAgain, "live attempt" },
        { Fault.ChargesOnlyTheFirstLine, "child run" },
        { Fault.PurgesEveryBudget, "purge" },
        { Fault.KeepsRunBudgetsAfterThePurge, "purge" },
        { Fault.KeepsTheReservationsOfAPurgedRun, "purge" },
        { Fault.PurgeDropsTheReservedBounds, "purge" },
        { Fault.DropsTheDecision, "decision" },
        { Fault.RecordsTheDecisionOfADenial, "decision" },
        { Fault.IgnoresTheEpoch, "decision" },
        { Fault.AcceptsAMismatchedDecision, "decision" },
        { Fault.IgnoresTheCallersTransaction, "transaction" },
        { Fault.SettleIgnoresTheCallersTransaction, "transaction" },
        { Fault.RecordsOnlyTheDecisionInATransaction, "transaction" },
        { Fault.IgnoresADecisionTheTransactionRecorded, "transaction" },
        { Fault.DropsTheJob, "transaction" },
        { Fault.DropsTheJob, "set" },
        { Fault.EnqueuesTheJobOfAnUnchangedSet, "set" },
        { Fault.ResetsConsumedOnAChange, "set" },
        { Fault.ChangesOnAConflict, "set" },
        { Fault.SwallowsInvalidTerms, "terms" },
        { Fault.TakesTheLinesTermsForAnExistingBudget, "terms" },
        { Fault.SetsABudgetOfAMissingWorkflow, "set" },
        { Fault.CreatesAnAbsentBudgetOfAnotherRun, "child run" },
        { Fault.StartsARunWithoutItsBudgets, "start" },
        { Fault.WritesTheBudgetsOfARejectedStart, "start" },
        { Fault.IgnoresTheApprovalUse, "approval" },
        { Fault.IgnoresAnOpenApprovalUse, "approval" },
        { Fault.WrapsTheConsumed, "overflow" },
        { Fault.LowersAStoppedConsumed, "overflow" },
        { Fault.WrapsTheReserved, "overflow" },
        { Fault.SweepsTheBudgetsOfALiveJob, "standalone" },
        { Fault.KeepsRunBudgetsAfterThePurge, "standalone" },
        { Fault.KeepsTheReservationsOfAPurgedRun, "standalone" },
        { Fault.PurgeDropsTheReservedBounds, "standalone" },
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

        await Clauses[clause](new WithoutBudgets(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: Budgets not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutBudgets(new RecordingOutput(), ConformanceCapabilities.Budgets);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_20_Budgets_ASettleChargesOnce_AndAReleaseChargesNothing);

        Assert.Contains(nameof(IBudgetStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_20_Budgets_ASettleChargesOnce_AndAReleaseChargesNothing);

        Assert.Contains("does not declare Budgets", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.Budgets;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedBudgetStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));

        protected override DbTransaction BeginTransaction(IJobStore store) => ((PlantedBudgetStore)store).Memory.BeginTransaction();
    }

    private sealed class WithoutBudgets(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's budgets with one planted fault. With <see cref="Fault.None"/> every call forwards
    /// unchanged. A fault the In-Memory store cannot be made to commit is shown through the reads: a charge or a
    /// bound it adds, a budget it hides, or one it keeps after its delete.
    /// </summary>
    private sealed class PlantedBudgetStore(InMemoryJobStore memory, Fault fault)
        : DelegatingJobStore(memory), IJobStore, IBudgetStore, IAgentControlStore, IGovernanceAuditStore, IRunIndexStore
    {
        private const int Racers = 12;
        private static readonly TimeSpan RaceWait = TimeSpan.FromMilliseconds(50);
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, BudgetReservation> _reserved = [];
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _extraConsumed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _extraReserved = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BudgetRow> _kept = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Arrived, TaskCompletionSource Released)> _barriers = new(StringComparer.Ordinal);

        public InMemoryJobStore Memory => memory;

        public async ValueTask<BudgetReserveResult> ReserveAsync(
            BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            Remember(reservation.Lines.Select(l => l.BudgetKey));
            if (fault == Fault.IgnoresTheCallersTransaction)
            {
                transaction = null;
            }
            switch (fault)
            {
                case Fault.RacesTheSum:
                    return await RaceAsync(reservation, now, cancellationToken);
                case Fault.IgnoresTheAttemptNumber when await memory.GetJobAsync(reservation.JobId, cancellationToken) is { State: JobState.Leased } job:
                    reservation = reservation with { Attempt = job.Attempt };
                    break;
                case Fault.IgnoresTheLeaseExpiry:
                    now -= TimeSpan.FromDays(1);
                    break;
                case Fault.ChargesOnlyTheFirstLine when reservation.Lines.Count > 0:
                    reservation = reservation with { Lines = [reservation.Lines[0]] };
                    break;
                case Fault.DropsTheDecision:
                    reservation = reservation with { Decision = null };
                    break;
                case Fault.RecordsOnlyTheDecisionInATransaction when transaction is not null && reservation.Decision is { } decision:
                    await memory.RecordDecisionAsync(decision, now, transaction, cancellationToken);
                    return new BudgetReserveResult.Reserved();
                case Fault.IgnoresADecisionTheTransactionRecorded when transaction is not null && reservation.Decision is not null:
                    reservation = reservation with { Decision = null };
                    break;
                case Fault.IgnoresTheEpoch when reservation.Decision is { } decision:
                    reservation = reservation with { Decision = decision with { ControlEpoch = await memory.ReadControlEpochAsync(cancellationToken) } };
                    break;
                case Fault.AcceptsAMismatchedDecision when reservation.Decision is { } decision && !Funds(decision, reservation):
                    reservation = reservation with { Decision = null };
                    break;
                case Fault.CountsTheLiveBoundsOnASoftBudget:
                    foreach (var row in await memory.GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken))
                    {
                        if (row is { Mode: BudgetMode.Soft, Limit: { } limit } && row.Consumed + row.Reserved + (reservation.Bound ?? 0) > limit)
                        {
                            return new BudgetReserveResult.Denied(row.BudgetKey, BudgetDenial.Exhausted);
                        }
                    }
                    break;
            }
            var existed = fault == Fault.TakesTheLinesTermsForAnExistingBudget
                ? (await memory.GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken)).Select(r => r.BudgetKey).ToHashSet()
                : [];

            BudgetReserveResult result;
            try
            {
                result = await memory.ReserveAsync(reservation, now, transaction, cancellationToken);
            }
            catch (ArgumentException) when (fault == Fault.SwallowsInvalidTerms)
            {
                return new BudgetReserveResult.Denied(reservation.Lines.FirstOrDefault()?.BudgetKey ?? "", BudgetDenial.NoBound);
            }
            if (result is BudgetReserveResult.Reserved)
            {
                Track(reservation);
            }

            switch (fault, result)
            {
                case (Fault.ReservesWithNoBoundOnAHardBudget, BudgetReserveResult.Denied { Reason: BudgetDenial.NoBound }):
                    var unbounded = reservation with { Bound = 0 };
                    var forced = await memory.ReserveAsync(unbounded, now, transaction, cancellationToken);
                    Track(unbounded);
                    return forced;
                case (Fault.DeniesAtTheLimit, BudgetReserveResult.Reserved):
                    foreach (var row in await memory.GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken))
                    {
                        if (row is { Mode: BudgetMode.Hard } && row.Consumed + row.Reserved == row.Limit)
                        {
                            await memory.ReleaseAsync(reservation.ReservationId, cancellationToken: cancellationToken);
                            return new BudgetReserveResult.Denied(row.BudgetKey, BudgetDenial.Exhausted);
                        }
                    }
                    break;
                case (Fault.WrapsTheSum, BudgetReserveResult.Denied { Reason: BudgetDenial.Exhausted }) when reservation.Bound is { } wrapping:
                    var wrapped = await memory.GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken);
                    if (wrapped.All(row => unchecked(row.Consumed + row.Reserved + wrapping) <= row.Limit))
                    {
                        return new BudgetReserveResult.Reserved();
                    }
                    break;
                case (Fault.InsertsTheLinesThatFit, BudgetReserveResult.Denied denied):
                    var rest = reservation.Lines.Where(l => l.BudgetKey != denied.BudgetKey).ToList();
                    while (rest.Count > 0
                        && await memory.ReserveAsync(reservation with { ReservationId = Guid.NewGuid(), Lines = rest, Decision = null }, now, cancellationToken: cancellationToken)
                            is BudgetReserveResult.Denied next)
                    {
                        rest.RemoveAll(l => l.BudgetKey == next.BudgetKey);
                    }
                    break;
                case (Fault.CreatesTheAbsentBudgetsOnADenial, BudgetReserveResult.Denied):
                    foreach (var line in reservation.Lines)
                    {
                        await memory.SetBudgetAsync(line, null, now, cancellationToken: cancellationToken);
                    }
                    break;
                case (Fault.IgnoresTheApprovalUse or Fault.IgnoresAnOpenApprovalUse, BudgetReserveResult.ApprovalUsed)
                    when fault == Fault.IgnoresTheApprovalUse || transaction is not null:
                    var unapproved = reservation with { Decision = reservation.Decision! with { ApprovalId = null } };
                    var taken = await memory.ReserveAsync(unapproved, now, transaction, cancellationToken);
                    if (taken is BudgetReserveResult.Reserved)
                    {
                        Track(unapproved);
                    }
                    return taken;
                case (Fault.DeniesInTheGivenLineOrder, BudgetReserveResult.Denied denied):
                    return await FirstUnfitInGivenOrderAsync(reservation, cancellationToken) ?? denied;
                case (Fault.ChecksTheIdBeforeTheAttempt, BudgetReserveResult.AttemptNotLive) when Tracked(reservation.ReservationId) is not null:
                    return new BudgetReserveResult.AlreadyReserved();
                case (Fault.ReservesARepeatAgain, BudgetReserveResult.AlreadyReserved):
                    var again = reservation with { ReservationId = Guid.NewGuid(), Decision = null };
                    if (await memory.ReserveAsync(again, now, cancellationToken: cancellationToken) is BudgetReserveResult.Reserved)
                    {
                        Track(again);
                    }
                    break;
                case (Fault.RecordsTheDecisionOfADenial, BudgetReserveResult.Denied) when reservation.Decision is { } decision:
                    await memory.RecordDecisionAsync(decision, now, cancellationToken: cancellationToken);
                    break;
                case (Fault.CreatesAnAbsentBudgetOfAnotherRun, BudgetReserveResult.Reserved):
                    foreach (var line in reservation.Lines.Where(l => l.WorkflowId is { } other && other != reservation.WorkflowId))
                    {
                        await memory.SetBudgetAsync(line with { WorkflowId = null }, null, now, cancellationToken: cancellationToken);
                    }
                    break;
                case (Fault.TakesTheLinesTermsForAnExistingBudget, BudgetReserveResult.Reserved):
                    foreach (var line in reservation.Lines.Where(l => existed.Contains(l.BudgetKey)))
                    {
                        await memory.SetBudgetAsync(line, null, now, cancellationToken: cancellationToken);
                    }
                    break;
            }
            return result;
        }

        public async ValueTask<BudgetCloseResult> SettleAsync(
            Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var reservation = Tracked(reservationId);
            if (fault is Fault.IgnoresTheCallersTransaction or Fault.SettleIgnoresTheCallersTransaction)
            {
                transaction = null;
            }
            actual = fault switch
            {
                Fault.CapsTheActualAtTheBound when actual is { } spent && reservation?.Bound is { } bound => Math.Min(spent, bound),
                Fault.SettlesNoActualAtZero when actual is null => 0,
                _ => actual,
            };
            var reservedBefore = fault is Fault.IgnoresTheReclaimCorrection or Fault.LowersAStoppedConsumed && reservation is not null
                ? await ReservedAsync(reservation, cancellationToken)
                : 0;
            var consumedBefore = fault is Fault.WrapsTheConsumed or Fault.LowersAStoppedConsumed && reservation is not null
                ? (await memory.GetBudgetsAsync([reservation.Lines[0].BudgetKey], cancellationToken)).Single().Consumed
                : 0;
            var charged = actual ?? reservation?.Bound ?? 0;

            var settled = await memory.SettleAsync(reservationId, actual, transaction, cancellationToken);

            switch (fault, settled)
            {
                case (Fault.SettlesTwice, BudgetCloseResult.AlreadyClosed) when reservation is not null:
                    Charge(reservation, actual ?? reservation.Bound ?? 0);
                    return BudgetCloseResult.Closed;
                case (Fault.IgnoresTheReclaimCorrection, BudgetCloseResult.Closed)
                    when reservation is not null && await ReservedAsync(reservation, cancellationToken) == reservedBefore:
                    Charge(reservation, (reservation.Bound ?? 0) - (actual ?? reservation.Bound ?? 0));
                    break;
                case (Fault.WrapsTheConsumed, BudgetCloseResult.Closed) when reservation is not null && (Int128)consumedBefore + charged > long.MaxValue:
                    Charge(reservation, unchecked(consumedBefore + charged - long.MaxValue));
                    break;
                case (Fault.LowersAStoppedConsumed, BudgetCloseResult.Closed)
                    when reservation is not null && consumedBefore == long.MaxValue && await ReservedAsync(reservation, cancellationToken) == reservedBefore:
                    Charge(reservation, charged - (reservation.Bound ?? 0));
                    break;
            }
            return settled;
        }

        public async ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var released = await memory.ReleaseAsync(reservationId, fault == Fault.IgnoresTheCallersTransaction ? null : transaction, cancellationToken);
            if (fault == Fault.ReleaseChargesTheBound && released == BudgetCloseResult.Closed && Tracked(reservationId) is { } reservation)
            {
                Charge(reservation, reservation.Bound ?? 0);
            }
            return released;
        }

        public ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) => (fault, limit) switch
        {
            (_, < 1) => memory.ReclaimAsync(now, limit, cancellationToken),
            (Fault.ReclaimsALiveAttempt, _) => memory.ReclaimAsync(now.AddDays(1), limit, cancellationToken),
            (Fault.ReclaimIgnoresTheLeaseExpiry, _) => memory.ReclaimAsync(now.AddDays(-1), limit, cancellationToken),
            (Fault.IgnoresTheReclaimLimit, _) => memory.ReclaimAsync(now, memory.Bounds.MaxPurgeBatch, cancellationToken),
            _ => memory.ReclaimAsync(now, limit, cancellationToken),
        };

        public async ValueTask<BudgetSetResult> SetBudgetAsync(
            NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            Remember([budget.BudgetKey]);
            var set = await memory.SetBudgetAsync(
                budget, fault == Fault.DropsTheJob ? null : job, now, fault == Fault.IgnoresTheCallersTransaction ? null : transaction, cancellationToken);
            switch (fault, set)
            {
                case (Fault.EnqueuesTheJobOfAnUnchangedSet, BudgetSetResult.Unchanged or BudgetSetResult.Conflict) when job is not null:
                    await memory.EnqueueAsync(job, now, cancellationToken: cancellationToken);
                    break;
                case (Fault.ResetsConsumedOnAChange, BudgetSetResult.Changed):
                    var row = Assert.Single(await memory.GetBudgetsAsync([budget.BudgetKey], cancellationToken));
                    lock (_gate)
                    {
                        _extraConsumed[budget.BudgetKey] = -row.Consumed;
                    }
                    break;
                case (Fault.ChangesOnAConflict, BudgetSetResult.Conflict):
                    return BudgetSetResult.Changed;
                case (Fault.SetsABudgetOfAMissingWorkflow, BudgetSetResult.NotFound):
                    return BudgetSetResult.Created;
            }
            return set;
        }

        public async ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
        {
            var rows = await memory.GetBudgetsAsync(budgetKeys, cancellationToken);
            lock (_gate)
            {
                var kept = _kept.Values.Where(k => budgetKeys.Contains(k.BudgetKey) && rows.All(r => r.BudgetKey != k.BudgetKey));
                return rows.Where(r => !_hidden.Contains(r.BudgetKey))
                    .Concat(kept)
                    .Select(r => r with
                    {
                        Consumed = r.Consumed + _extraConsumed.GetValueOrDefault(r.BudgetKey),
                        Reserved = fault == Fault.WrapsTheReserved && r.Reserved == long.MaxValue
                            ? _reserved.Values.Where(v => v.Lines.Any(l => l.BudgetKey == r.BudgetKey)).Aggregate(0L, (sum, v) => unchecked(sum + (v.Bound ?? 0)))
                            : r.Reserved + _extraReserved.GetValueOrDefault(r.BudgetKey),
                    })
                    .OrderBy(r => r.BudgetKey, StringComparer.Ordinal)
                    .ToList();
            }
        }

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var started = await memory.StartRunAsync(
                workflow, now, stateAddress, state, attributes, fault == Fault.StartsARunWithoutItsBudgets ? null : budgets, summary, transaction, cancellationToken);
            if (fault == Fault.WritesTheBudgetsOfARejectedStart && started != WorkflowEnqueueResult.Ok)
            {
                foreach (var budget in budgets ?? [])
                {
                    await memory.SetBudgetAsync(budget with { WorkflowId = null }, null, now, cancellationToken: cancellationToken);
                }
            }
            return started;
        }

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);

        async ValueTask<int> IJobStore.PurgeTerminalAsync(
            TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken)
        {
            string[] keys;
            lock (_gate)
            {
                keys = [.. _keys];
            }
            var before = await memory.GetBudgetsAsync(keys, cancellationToken);
            var purged = await memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
            var after = await memory.GetBudgetsAsync(keys, cancellationToken);
            var swept = new List<string>();
            if (fault == Fault.SweepsTheBudgetsOfALiveJob)
            {
                foreach (var row in after)
                {
                    if (row.WorkflowId is { } id && await memory.GetWorkflowAsync(id, cancellationToken) is null)
                    {
                        swept.Add(row.BudgetKey);
                    }
                }
            }
            lock (_gate)
            {
                _hidden.UnionWith(swept);
                foreach (var row in before)
                {
                    var left = after.FirstOrDefault(r => r.BudgetKey == row.BudgetKey);
                    switch (fault)
                    {
                        case Fault.PurgesEveryBudget:
                            _hidden.Add(row.BudgetKey);
                            break;
                        case Fault.KeepsRunBudgetsAfterThePurge when left is null:
                            _kept[row.BudgetKey] = row;
                            break;
                        case Fault.KeepsTheReservationsOfAPurgedRun when left is not null && row.Reserved > left.Reserved:
                            _extraReserved[row.BudgetKey] = _extraReserved.GetValueOrDefault(row.BudgetKey) + row.Reserved - left.Reserved;
                            break;
                        case Fault.PurgeDropsTheReservedBounds when left is not null:
                            _extraConsumed[row.BudgetKey] = _extraConsumed.GetValueOrDefault(row.BudgetKey) - (left.Consumed - row.Consumed);
                            break;
                    }
                }
            }
            return purged;
        }

        /// <summary>
        /// Checks the lines against a read taken before the store's lock: once enough racers have read, each one
        /// whose stale read said it fits is let in, and the store's denial is shown as a bound reserved past it.
        /// </summary>
        private async Task<BudgetReserveResult> RaceAsync(BudgetReservation reservation, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var seen = await GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken);
            TaskCompletionSource released;
            lock (_gate)
            {
                var key = reservation.Lines[0].BudgetKey;
                var (arrived, barrier) = _barriers.GetValueOrDefault(key, (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
                _barriers[key] = (arrived + 1, barrier);
                if (arrived + 1 >= Racers)
                {
                    barrier.TrySetResult();
                }
                released = barrier;
            }
            await Task.WhenAny(released.Task, Task.Delay(RaceWait, cancellationToken));
            var reserved = await memory.ReserveAsync(reservation, now, cancellationToken: cancellationToken);
            var fitted = reservation.Bound is { } bound && seen.All(row => row is not { Mode: BudgetMode.Hard, Limit: { } limit } || row.Consumed + row.Reserved + bound <= limit);
            if (reserved is BudgetReserveResult.Denied { Reason: BudgetDenial.Exhausted } && fitted)
            {
                lock (_gate)
                {
                    foreach (var line in reservation.Lines)
                    {
                        _extraReserved[line.BudgetKey] = _extraReserved.GetValueOrDefault(line.BudgetKey) + reservation.Bound!.Value;
                    }
                }
                return new BudgetReserveResult.Reserved();
            }
            if (reserved is BudgetReserveResult.Reserved)
            {
                Track(reservation);
            }
            return reserved;
        }

        private async Task<BudgetReserveResult.Denied?> FirstUnfitInGivenOrderAsync(BudgetReservation reservation, CancellationToken cancellationToken)
        {
            var rows = await memory.GetBudgetsAsync([.. reservation.Lines.Select(l => l.BudgetKey)], cancellationToken);
            foreach (var line in reservation.Lines)
            {
                var row = rows.FirstOrDefault(r => r.BudgetKey == line.BudgetKey);
                var (mode, limit, consumed, reserved) = row is null ? (line.Mode, line.Limit, 0L, 0L) : (row.Mode, row.Limit, row.Consumed, row.Reserved);
                var fits = mode == BudgetMode.Hard
                    ? reservation.Bound is { } bound && consumed + reserved + bound <= limit
                    : limit is null || consumed < limit;
                if (!fits)
                {
                    return new BudgetReserveResult.Denied(line.BudgetKey, BudgetDenial.Exhausted);
                }
            }
            return null;
        }

        private static bool Funds(GovernanceRecord decision, BudgetReservation reservation)
            => decision is { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow }
                && decision.ExecutionId == reservation.JobId && decision.Attempt == reservation.Attempt;

        private async Task<long> ReservedAsync(BudgetReservation reservation, CancellationToken cancellationToken)
            => (await memory.GetBudgetsAsync([reservation.Lines[0].BudgetKey], cancellationToken)).Single().Reserved;

        private void Remember(IEnumerable<string> keys)
        {
            lock (_gate)
            {
                _keys.UnionWith(keys);
            }
        }

        private void Track(BudgetReservation reservation)
        {
            lock (_gate)
            {
                _reserved[reservation.ReservationId] = reservation;
            }
        }

        private BudgetReservation? Tracked(Guid reservationId)
        {
            lock (_gate)
            {
                return _reserved.GetValueOrDefault(reservationId);
            }
        }

        private void Charge(BudgetReservation reservation, long amount)
        {
            lock (_gate)
            {
                foreach (var line in reservation.Lines)
                {
                    _extraConsumed[line.BudgetKey] = _extraConsumed.GetValueOrDefault(line.BudgetKey) + amount;
                }
            }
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

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
            => memory.DeleteOrphanedControlsAsync(cancellationToken);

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
