using System.Data.Common;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IBudgetStore</c>, like
/// <see cref="IAgentControlStore"/>) that keeps the budgets of BackWave Agents and the reservations drawn on them.
/// <para>
/// A budget is a row keyed by its budget key that counts one unit, such as tokens or currency micro-units. It
/// stores only what was spent, <see cref="BudgetRow.Consumed"/>. What is reserved is never stored: it is the
/// sum of the bounds of the live reservation lines, read under the budget's lock, so a reservation that is gone
/// can never leave a total behind that denies forever. A reservation holds one line per budget it draws on, and
/// every line of it moves from one state to the next together: it is reserved, then settled at its actual,
/// released when its call was never dispatched, or reclaimed at its bound when its attempt died first.
/// </para>
/// <para>
/// A budget row that names a workflow is run-scoped. It is deleted with that workflow, and so is every
/// reservation of the workflow. A job outside any workflow reserves under its own job id. Its budgets and
/// reservations stay while the job exists and are deleted after its purge. A budget row that names none, at
/// definition, scope attribute, or global scope, is operator configuration and outlives every run. Every write
/// locks the budget rows it touches in ascending ordinal budget key order, and then the reservation lines.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IBudgetStore
{
    /// <summary>
    /// Reserves <see cref="BudgetReservation.Bound"/> on every budget of <paramref name="reservation"/>, all in
    /// one transaction: it creates each budget that is absent from its terms, locks every budget in ascending
    /// key order, checks that the reserving attempt is live, checks every line, and inserts the lines. A
    /// <see cref="BudgetMode.Hard"/> line fits when the reservation has a bound and consumed plus the live bounds
    /// plus this bound is at most the limit. A <see cref="BudgetMode.Soft"/> line fits while consumed is below
    /// its limit, or always when it has none. With a <see cref="BudgetReservation.Decision"/>, the decision is
    /// recorded in the same transaction under the checks of <see cref="IGovernanceAuditStore.RecordDecisionAsync"/>.
    /// Anything other than <see cref="BudgetReserveResult.Reserved"/> writes nothing, not even an absent budget.
    /// </summary>
    /// <param name="reservation">The reservation. Its id is the caller's, so a retry reserves nothing new.</param>
    /// <param name="now">The instant the lease is checked at and the decision is stamped with.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the reservation commits or rolls back with the caller's transaction, sees the
    /// decisions the transaction recorded, and a Reserved result is provisional: the checks run again at its
    /// commit, which fails when one no longer holds. A
    /// store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c> rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The first that applies, checked in this order: <see cref="BudgetReserveResult.AttemptNotLive"/> when the
    /// job is not leased at the reservation's attempt or its lease expired at <paramref name="now"/>;
    /// <see cref="BudgetReserveResult.AlreadyReserved"/> when a reservation with this id exists, in any state;
    /// then, for a decision, the result for each outcome of
    /// <see cref="IGovernanceAuditStore.RecordDecisionAsync"/> other than <see cref="GovernanceWriteResult.Recorded"/>,
    /// which writes nothing: <see cref="BudgetReserveResult.AlreadyReserved"/> when its record exists,
    /// <see cref="BudgetReserveResult.EpochMoved"/> when its control epoch moved, and
    /// <see cref="BudgetReserveResult.ApprovalUsed"/> when it names an approval that a decision of another
    /// action names, recorded or funded;
    /// <see cref="BudgetReserveResult.Denied"/> for the first line, in key order, that does not fit; else
    /// <see cref="BudgetReserveResult.Reserved"/>. A store whose decision write gains an outcome also gains its
    /// result here, and never reserves for it.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The reservation has no line, two lines with one key, lines of two units, or a line whose existing budget
    /// counts another unit; a line's terms are not valid (see <see cref="NewBudget"/>); the bound is negative;
    /// the decision is not an <see cref="GovernanceDecision.Allow"/> effect decision of the reserving job and
    /// attempt; or <paramref name="transaction"/> is not a transaction of this store. Nothing is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<BudgetReserveResult> ReserveAsync(
        BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a reservation at <paramref name="actual"/>, once. A reserved reservation adds the actual to the
    /// consumed of each of its budgets. A reclaimed one, which was charged its bound, adds the actual less the
    /// bound, so a late settle corrects the reclaim. The state moves to settled, so a second settle changes nothing.
    /// An actual above the bound is charged in full. A charge never wraps: a consumed that would pass
    /// <see cref="long.MaxValue"/> stays at it, and no later charge or correction moves it, so the budget stays spent.
    /// </summary>
    /// <param name="reservationId">The reservation.</param>
    /// <param name="actual">What the call spent, or null when it reported nothing, which settles at the bound, or at 0 with no bound.</param>
    /// <param name="transaction">Optional, as in <see cref="ReserveAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="BudgetCloseResult.Closed"/> when it settled; <see cref="BudgetCloseResult.AlreadyClosed"/> when it
    /// was settled or released before; <see cref="BudgetCloseResult.NotFound"/> when no reservation has this id.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="actual"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="transaction"/> is not a transaction of this store.</exception>
    ValueTask<BudgetCloseResult> SettleAsync(
        Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Releases a reserved reservation whose call was never dispatched: it charges nothing, and its bound no longer counts.</summary>
    /// <param name="reservationId">The reservation.</param>
    /// <param name="transaction">Optional, as in <see cref="ReserveAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="BudgetCloseResult.Closed"/> when it released; <see cref="BudgetCloseResult.AlreadyClosed"/> when it
    /// was settled, released, or reclaimed before; <see cref="BudgetCloseResult.NotFound"/> when no reservation has this id.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="transaction"/> is not a transaction of this store.</exception>
    ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Charges each reserved reservation whose attempt is dead at its full bound, and marks it reclaimed. An
    /// attempt is dead when its job is gone, is not leased at that attempt, or its lease expired at
    /// <paramref name="now"/>; the lease row need not have been swept. Each reservation is its own transaction.
    /// </summary>
    /// <param name="now">The instant the leases are checked at.</param>
    /// <param name="limit">The most reservations to reclaim, at least 1, clamped to <see cref="StoreBounds.MaxPurgeBatch"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many reservations were reclaimed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a budget with consumed 0, or changes the mode and the limit of the one with its key, and enqueues
    /// <paramref name="job"/>, all in one transaction. What was consumed and reserved is kept. Terms that name a
    /// segment a run continued from (see <see cref="IRunContinuationStore"/>) are set on the run's current segment.
    /// </summary>
    /// <param name="budget">The budget's terms.</param>
    /// <param name="job">A job to enqueue with the change, or null. Not enqueued unless the result is Created or Changed.</param>
    /// <param name="now">The instant the job is enqueued at.</param>
    /// <param name="transaction">Optional, as in <see cref="ReserveAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="BudgetSetResult.Created"/>, <see cref="BudgetSetResult.Changed"/>, or
    /// <see cref="BudgetSetResult.Unchanged"/> when the budget has these terms already; or, changing nothing,
    /// <see cref="BudgetSetResult.NotFound"/> when the terms name a workflow that does not exist, or
    /// <see cref="BudgetSetResult.Conflict"/> when it counts another unit or names another workflow.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The terms are not valid (see <see cref="NewBudget"/>), or <paramref name="transaction"/> is not a transaction of this store.
    /// </exception>
    ValueTask<BudgetSetResult> SetBudgetAsync(
        NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Reads the budgets with <paramref name="budgetKeys"/>, each with its live reserved total, in one consistent read.</summary>
    /// <param name="budgetKeys">The keys.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The budgets that exist, in ascending key order.</returns>
    ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default);
}

/// <summary>How a budget decides a reservation.</summary>
public enum BudgetMode
{
    /// <summary>
    /// A reservation needs a bound, and fits only when consumed plus every live bound plus its own bound stays
    /// within the limit. The limit holds whenever every bound holds.
    /// </summary>
    Hard,

    /// <summary>A reservation fits while consumed is below the limit, so the budget overruns by the calls in flight. With no limit it only counts.</summary>
    Soft,
}

/// <summary>A budget's terms: the row a reservation creates when it is absent, or what <see cref="IBudgetStore.SetBudgetAsync"/> writes.</summary>
public sealed record NewBudget
{
    /// <summary>The longest budget key, in characters.</summary>
    public const int MaxKeyLength = 512;

    /// <summary>The longest unit, in characters.</summary>
    public const int MaxUnitLength = 64;

    /// <summary>The budget's key, 1 to <see cref="MaxKeyLength"/> visible ASCII characters.</summary>
    public required string BudgetKey { get; init; }

    /// <summary>How it decides a reservation.</summary>
    public required BudgetMode Mode { get; init; }

    /// <summary>What it counts, 1 to <see cref="MaxUnitLength"/> visible ASCII characters, for example <c>tokens</c>.</summary>
    public required string Unit { get; init; }

    /// <summary>The most it may spend, 0 or more. A <see cref="BudgetMode.Hard"/> budget needs one; a Soft budget with none only counts.</summary>
    public long? Limit { get; init; }

    /// <summary>
    /// The workflow (segment) of a run-scoped budget, which is deleted with it; null for a budget that outlives every
    /// run. <see cref="IBudgetStore.SetBudgetAsync"/> returns <see cref="BudgetSetResult.NotFound"/> for an id that
    /// names no workflow. A job outside any workflow gets a budget under its own job id only from a line of its
    /// reservation, and that budget is deleted after the job's purge.
    /// </summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Throws when the terms are not valid. Every store checks them the same way.</summary>
    /// <param name="paramName">The parameter the terms came in.</param>
    /// <exception cref="ArgumentException">The key or the unit is not valid, the limit is negative, or a Hard budget has none.</exception>
    public void Validate(string paramName)
    {
        if (!IsText(BudgetKey, MaxKeyLength))
        {
            throw new ArgumentException($"A budget key is 1 to {MaxKeyLength} visible ASCII characters; got '{BudgetKey}'.", paramName);
        }
        if (!IsText(Unit, MaxUnitLength))
        {
            throw new ArgumentException($"Budget {BudgetKey}: a unit is 1 to {MaxUnitLength} visible ASCII characters; got '{Unit}'.", paramName);
        }
        if (Limit < 0)
        {
            throw new ArgumentException($"Budget {BudgetKey}: its limit is {Limit}, and a limit is 0 or more.", paramName);
        }
        if (Mode == BudgetMode.Hard && Limit is null)
        {
            throw new ArgumentException($"Budget {BudgetKey} is Hard and has no limit. A Hard budget needs one.", paramName);
        }
    }

    /// <summary>Checks a run's own budgets before its start writes anything. Every store checks them the same way.</summary>
    /// <param name="workflowId">The run's workflow, which each budget must name.</param>
    /// <param name="budgets">The run's own budgets, or null for none.</param>
    /// <returns>The budgets.</returns>
    /// <exception cref="ArgumentException">A budget is null or not valid, names another workflow, or shares its key with another.</exception>
    internal static NewBudget[] RunBudgets(Guid workflowId, IReadOnlyCollection<NewBudget>? budgets)
    {
        NewBudget[] owned = [.. budgets ?? []];
        foreach (var budget in owned)
        {
            ArgumentNullException.ThrowIfNull(budget, nameof(budgets));
            budget.Validate(nameof(budgets));
            if (budget.WorkflowId != workflowId)
            {
                throw new ArgumentException($"Budget {budget.BudgetKey} of run {workflowId} names workflow {budget.WorkflowId}; a run's own budget names the run.", nameof(budgets));
            }
        }
        if (owned.Select(b => b.BudgetKey).Distinct(StringComparer.Ordinal).Count() != owned.Length)
        {
            throw new ArgumentException($"Two budgets of run {workflowId} have one key.", nameof(budgets));
        }
        return owned;
    }

    private static bool IsText(string? text, int maxLength)
        => text is { Length: > 0 } && text.Length <= maxLength && text.All(c => c is >= '!' and <= '~');
}

/// <summary>A reservation: one bound, drawn on every budget of <see cref="Lines"/> at once, for one attempt of one job.</summary>
public sealed record BudgetReservation
{
    /// <summary>The reservation's id, the caller's.</summary>
    public required Guid ReservationId { get; init; }

    /// <summary>
    /// The workflow (segment) of the reserving job, or the job's own id when it is outside any workflow. The
    /// reservation is deleted with that workflow, or after the job's purge.
    /// </summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The reserving job.</summary>
    public required Guid JobId { get; init; }

    /// <summary>The reserving attempt. The reservation lives as long as this attempt's lease.</summary>
    public required int Attempt { get; init; }

    /// <summary>The most the call can spend, 0 or more, or null when it is not known, which every Hard budget denies.</summary>
    public long? Bound { get; init; }

    /// <summary>The terms of every budget it draws on, all of one unit. A budget that is absent is created from them; one that exists keeps its own.</summary>
    public required IReadOnlyList<NewBudget> Lines { get; init; }

    /// <summary>
    /// The <see cref="GovernanceDecision.Allow"/> effect decision this reservation funds, recorded in the same
    /// transaction, or null. It names <see cref="JobId"/> as its execution and <see cref="Attempt"/> as its attempt.
    /// </summary>
    public GovernanceRecord? Decision { get; init; }

    /// <summary>
    /// Throws when the reservation is not valid. Every store checks it the same way, and then checks the decision
    /// against its own bounds.
    /// </summary>
    /// <param name="paramName">The parameter the reservation came in.</param>
    /// <exception cref="ArgumentException">
    /// It has no line, a line that is not valid, two lines with one key, lines of two units, or a negative bound,
    /// or its decision is not an Allow effect decision of the reserving job and attempt with its control epoch.
    /// </exception>
    internal void Validate(string paramName)
    {
        if (Lines is not { Count: > 0 } lines)
        {
            throw new ArgumentException("A reservation draws on at least one budget.", paramName);
        }
        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line, paramName);
            line.Validate(paramName);
        }
        if (lines.Select(l => l.BudgetKey).Distinct(StringComparer.Ordinal).Count() != lines.Count)
        {
            throw new ArgumentException("A reservation draws on each budget once; two of its lines have one key.", paramName);
        }
        if (lines.Select(l => l.Unit).Distinct(StringComparer.Ordinal).Count() != 1)
        {
            throw new ArgumentException("A reservation draws one unit; its lines count more than one.", paramName);
        }
        if (Bound < 0)
        {
            throw new ArgumentException($"A reservation's bound is 0 or more; got {Bound}.", paramName);
        }
        if (Decision is { } decision
            && (decision is not { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow, ControlEpoch: not null }
                || decision.ExecutionId != JobId || decision.Attempt != Attempt))
        {
            throw new ArgumentException(
                "A reservation's decision is an Allow effect decision of the reserving job and attempt, with its control epoch.", paramName);
        }
    }
}

/// <summary>What <see cref="IBudgetStore.ReserveAsync"/> did.</summary>
public abstract record BudgetReserveResult
{
    private BudgetReserveResult()
    {
    }

    /// <summary>Every line was inserted, and the decision recorded.</summary>
    public sealed record Reserved : BudgetReserveResult;

    /// <summary>A reservation with this id, or its decision's record, exists. Nothing changed.</summary>
    public sealed record AlreadyReserved : BudgetReserveResult;

    /// <summary>A line does not fit. Nothing changed.</summary>
    /// <param name="BudgetKey">The first budget, in key order, that does not fit.</param>
    /// <param name="Reason">Why it does not fit.</param>
    public sealed record Denied(string BudgetKey, BudgetDenial Reason) : BudgetReserveResult;

    /// <summary>The reserving attempt is not leased, is not the job's current attempt, or its lease expired. Nothing changed.</summary>
    public sealed record AttemptNotLive : BudgetReserveResult;

    /// <summary>The control epoch moved since the decision. Nothing changed; decide again.</summary>
    public sealed record EpochMoved : BudgetReserveResult;

    /// <summary>A decision of another action already names the decision's approval. Nothing changed; an approval allows one action.</summary>
    public sealed record ApprovalUsed : BudgetReserveResult;

    /// <summary>
    /// What a reservation returns for the result its decision's write would have, or null when the decision lets
    /// it go on: it has none, or the write would record it. A result it does not know throws, so a new refusal
    /// of the decision write can never reserve.
    /// </summary>
    internal static BudgetReserveResult? RefusalOf(GovernanceWriteResult? decided) => decided switch
    {
        null or GovernanceWriteResult.Recorded => null,
        GovernanceWriteResult.AlreadyRecorded => new AlreadyReserved(),
        GovernanceWriteResult.AttemptNotLive => new AttemptNotLive(),
        GovernanceWriteResult.EpochMoved => new EpochMoved(),
        GovernanceWriteResult.ApprovalUsed => new ApprovalUsed(),
        _ => throw new InvalidOperationException($"A reservation's decision write would return {decided}, and a reservation has no result for it."),
    };
}

/// <summary>Why a budget denied a reservation.</summary>
public enum BudgetDenial
{
    /// <summary>The budget is Hard and the reservation has no bound.</summary>
    NoBound,

    /// <summary>The budget has too little left.</summary>
    Exhausted,
}

/// <summary>What <see cref="IBudgetStore.SettleAsync"/> or <see cref="IBudgetStore.ReleaseAsync"/> did.</summary>
public enum BudgetCloseResult
{
    /// <summary>The reservation settled or released.</summary>
    Closed,

    /// <summary>The reservation was closed before. Nothing changed.</summary>
    AlreadyClosed,

    /// <summary>No reservation has this id. Nothing changed.</summary>
    NotFound,
}

/// <summary>What <see cref="IBudgetStore.SetBudgetAsync"/> did.</summary>
public enum BudgetSetResult
{
    /// <summary>The budget was created, and the job enqueued.</summary>
    Created,

    /// <summary>The budget's mode or limit changed, and the job was enqueued.</summary>
    Changed,

    /// <summary>The budget has these terms already. Nothing changed.</summary>
    Unchanged,

    /// <summary>The budget counts another unit or names another workflow. Nothing changed.</summary>
    Conflict,

    /// <summary>The terms name a workflow that does not exist. Nothing changed.</summary>
    NotFound,
}

/// <summary>A budget as stored, with what its live reservations hold.</summary>
public sealed record BudgetRow
{
    /// <summary>The budget's key.</summary>
    public required string BudgetKey { get; init; }

    /// <summary>How it decides a reservation.</summary>
    public required BudgetMode Mode { get; init; }

    /// <summary>What it counts.</summary>
    public required string Unit { get; init; }

    /// <summary>The most it may spend, or null for a Soft budget that only counts.</summary>
    public long? Limit { get; init; }

    /// <summary>What settled and reclaimed reservations charged it, at most <see cref="long.MaxValue"/>, where it stays once reached.</summary>
    public required long Consumed { get; init; }

    /// <summary>
    /// The sum of the bounds of its reserved lines, which are neither settled, released, nor reclaimed, or
    /// <see cref="long.MaxValue"/> when the sum passes it.
    /// </summary>
    public required long Reserved { get; init; }

    /// <summary>
    /// The workflow of a run-scoped budget, the job's own id for a budget that a job outside any workflow created
    /// from a reservation line, or null.
    /// </summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>
    /// Why this budget denies one more reservation of <paramref name="bound"/>, or null when it fits, as
    /// <see cref="IBudgetStore.ReserveAsync"/> decides it under the budget's lock.
    /// </summary>
    /// <param name="bound">The reservation's bound, or null when it has none.</param>
    /// <returns>The denial, or null.</returns>
    public BudgetDenial? Denial(long? bound) => (Mode, Limit) switch
    {
        (BudgetMode.Hard, _) when bound is null => BudgetDenial.NoBound,
        (BudgetMode.Hard, { } limit) when (Int128)Consumed + Reserved + bound > limit => BudgetDenial.Exhausted,
        (BudgetMode.Soft, { } limit) when Consumed >= limit => BudgetDenial.Exhausted,
        _ => null,
    };
}
