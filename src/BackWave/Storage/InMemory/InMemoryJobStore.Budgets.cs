using System.Data.Common;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IBudgetStore
{
    private BudgetLedger _ledger = new();

    /// <inheritdoc/>
    public ValueTask<BudgetReserveResult> ReserveAsync(
        BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        RequireValid(reservation);
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            if (memoryTransaction is null)
            {
                var reserved = ReserveLocked(_ledger, reservation, now, []);
                if (reserved is BudgetReserveResult.Reserved && reservation.Decision is { } recorded)
                {
                    AppendGovernanceRecordLocked(recorded, now);
                }
                return ValueTask.FromResult(reserved);
            }
            var result = ReserveLocked(PendingLedgerLocked(memoryTransaction), reservation, now, memoryTransaction.PendingGovernance);
            if (result is BudgetReserveResult.Reserved)
            {
                memoryTransaction.AddPendingBudget(new PendingBudget.Reserve(reservation, now, result));
                if (reservation.Decision is { } decision)
                {
                    memoryTransaction.AddPendingGovernance(() => new PendingGovernance.Decision(decision, now, OpenGovernanceSequenceLocked()));
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> SettleAsync(
        Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (actual < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(actual), actual, "An actual is 0 or more.");
        }
        return CloseAsync(new PendingBudget.Settle(reservationId, actual, default), transaction);
    }

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => CloseAsync(new PendingBudget.Release(reservationId, default), transaction);

    /// <inheritdoc/>
    public ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate)
        {
            var dead = _ledger.Reserved()
                .Where(r => !IsLiveLocked(r.JobId, r.Attempt, now))
                .Take(Math.Min(limit, _bounds.MaxPurgeBatch))
                .Select(r => r.ReservationId)
                .ToList();
            foreach (var id in dead)
            {
                _ledger.Reclaim(id);
            }
            return ValueTask.FromResult(dead.Count);
        }
    }

    /// <inheritdoc/>
    public ValueTask<BudgetSetResult> SetBudgetAsync(
        NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        budget.Validate(nameof(budget));
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            if (budget.WorkflowId is { } segment)
            {
                budget = budget with { WorkflowId = CurrentSegmentLocked(segment) };
            }
            if (budget.WorkflowId is { } workflowId && !_workflows.ContainsKey(workflowId) && memoryTransaction?.HasPendingWorkflow(workflowId) != true)
            {
                return ValueTask.FromResult(BudgetSetResult.NotFound);
            }
            if (memoryTransaction is not null)
            {
                var planned = PendingLedgerLocked(memoryTransaction).Set(budget);
                memoryTransaction.AddPendingBudget(new PendingBudget.Set(budget, planned));
                if (planned is BudgetSetResult.Created or BudgetSetResult.Changed && job is not null)
                {
                    memoryTransaction.AddPending(job, now);
                }
                return ValueTask.FromResult(planned);
            }
            var plan = _ledger.Clone();
            var result = plan.Set(budget);
            if (result is BudgetSetResult.Created or BudgetSetResult.Changed && job is not null)
            {
                var enqueued = EnqueueLocked(job, now);
                if (enqueued != EnqueueResult.Ok)
                {
                    throw new InvalidOperationException($"Setting budget {budget.BudgetKey} could not enqueue job {job.JobId}: {enqueued}.");
                }
            }
            _ledger = plan;
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budgetKeys);
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<BudgetRow>>([.. budgetKeys.Distinct().Order(StringComparer.Ordinal).Select(_ledger.Read).OfType<BudgetRow>()]);
        }
    }

    private ValueTask<BudgetCloseResult> CloseAsync(PendingBudget close, DbTransaction? transaction)
    {
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            if (memoryTransaction is null)
            {
                return ValueTask.FromResult(_ledger.Close(close));
            }
            var result = PendingLedgerLocked(memoryTransaction).Close(close);
            memoryTransaction.AddPendingBudget(close switch
            {
                PendingBudget.Settle settle => settle with { Result = result },
                PendingBudget.Release release => release with { Result = result },
                _ => throw new InvalidOperationException($"{close} is not a close."),
            });
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// The reservation's checks and, when it fits, its writes to <paramref name="ledger"/>, with its decision
    /// checked against the committed records and <paramref name="buffered"/>. The caller must hold the gate.
    /// </summary>
    private BudgetReserveResult ReserveLocked(
        BudgetLedger ledger, BudgetReservation reservation, DateTimeOffset now, IReadOnlyList<PendingGovernance> buffered)
        => !IsLiveLocked(reservation.JobId, reservation.Attempt, now) ? new BudgetReserveResult.AttemptNotLive()
            : ledger.Reserve(reservation, reservation.Decision is { } decision ? DecideLocked(decision, now, buffered) : null);

    private bool IsLiveLocked(Guid jobId, int attempt, DateTimeOffset now)
        => _jobs.TryGetValue(jobId, out var job) && job.State == JobState.Leased && job.Attempt == attempt && job.LeaseExpiry > now;

    /// <summary>The ledger as <paramref name="transaction"/> sees it: the committed one with its buffered budget writes on top.</summary>
    private BudgetLedger PendingLedgerLocked(InMemoryTransaction transaction)
    {
        var ledger = _ledger.Clone();
        foreach (var pending in transaction.PendingBudgets)
        {
            ReplayLocked(ledger, pending);
        }
        return ledger;
    }

    /// <summary>
    /// Fails the commit when a buffered budget write would now do something else than it said, or a budget it
    /// sets names a workflow that <paramref name="workflowExists"/> no longer finds or that a run continuation
    /// committed since moved the run's budgets away from. The caller must hold the gate.
    /// </summary>
    private void ValidatePendingBudgetsLocked(IReadOnlyList<PendingBudget> pending, Func<Guid, bool> workflowExists)
    {
        var ledger = _ledger.Clone();
        foreach (var write in pending)
        {
            if (!ReplayLocked(ledger, write)
                || write is PendingBudget.Set { Budget.WorkflowId: { } workflowId } && (!workflowExists(workflowId) || _continuedIn.ContainsKey(workflowId)))
            {
                throw new InvalidOperationException($"Transactional budget commit failed: {write} no longer applies.");
            }
        }
    }

    /// <summary>Applies the buffered budget writes. The commit applies them before the buffered governance writes, so a reserve's own decision is not recorded yet.</summary>
    private void ApplyPendingBudgetsLocked(IReadOnlyList<PendingBudget> pending)
    {
        foreach (var write in pending)
        {
            if (!ReplayLocked(_ledger, write)) // always-on assertion: validated above
            {
                throw new InvalidOperationException($"Transactional budget commit failed: {write} did not apply after the same commit checked it.");
            }
        }
    }

    /// <summary>
    /// Does <paramref name="write"/> to <paramref name="ledger"/>. True when it did what it said when it was
    /// buffered. Only a Reserved reserve is buffered, and its decision is checked against the committed records
    /// alone, as the buffered one is its own.
    /// </summary>
    private bool ReplayLocked(BudgetLedger ledger, PendingBudget write) => write switch
    {
        PendingBudget.Reserve r => ReserveLocked(ledger, r.Reservation, r.Now, []) == r.Result,
        PendingBudget.Set s => ledger.Set(s.Budget) == s.Result,
        _ => ledger.Close(write) == write switch
        {
            PendingBudget.Settle settle => settle.Result,
            PendingBudget.Release release => release.Result,
            _ => throw new InvalidOperationException($"Unknown budget write {write}."),
        },
    };

    private void RemoveBudgetsLocked(Guid workflowId) => _ledger.RemoveWorkflow(workflowId);

    /// <summary>Checks a run's own budgets before its start writes anything.</summary>
    private static NewBudget[] RequireRunBudgets(Guid workflowId, IReadOnlyCollection<NewBudget>? budgets)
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

    /// <summary>Creates a started run's own budgets. The caller must hold the gate.</summary>
    private void CreateRunBudgetsLocked(IEnumerable<NewBudget> budgets)
    {
        foreach (var budget in budgets)
        {
            _ledger.Set(budget);
        }
    }

    private void RequireValid(BudgetReservation reservation)
    {
        if (reservation.Lines is not { Count: > 0 } lines)
        {
            throw new ArgumentException("A reservation draws on at least one budget.", nameof(reservation));
        }
        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line, nameof(reservation));
            line.Validate(nameof(reservation));
        }
        if (lines.Select(l => l.BudgetKey).Distinct(StringComparer.Ordinal).Count() != lines.Count)
        {
            throw new ArgumentException("A reservation draws on each budget once; two of its lines have one key.", nameof(reservation));
        }
        if (lines.Select(l => l.Unit).Distinct(StringComparer.Ordinal).Count() != 1)
        {
            throw new ArgumentException("A reservation draws one unit; its lines count more than one.", nameof(reservation));
        }
        if (reservation.Bound < 0)
        {
            throw new ArgumentException($"A reservation's bound is 0 or more; got {reservation.Bound}.", nameof(reservation));
        }
        if (reservation.Decision is { } decision)
        {
            if (decision is not { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow, ControlEpoch: not null }
                || decision.ExecutionId != reservation.JobId || decision.Attempt != reservation.Attempt)
            {
                throw new ArgumentException(
                    "A reservation's decision is an Allow effect decision of the reserving job and attempt, with its control epoch.", nameof(reservation));
            }
            RequireWritable(decision);
        }
    }

    /// <summary>
    /// The budgets and their reservations. Entries are immutable, so a clone is a copy of the two maps, which a
    /// caller transaction plans on without touching the committed ledger.
    /// </summary>
    private sealed class BudgetLedger
    {
        private readonly SortedDictionary<string, BudgetEntry> _budgets;
        private readonly Dictionary<Guid, ReservationEntry> _reservations;
        private long _sequence;

        public BudgetLedger()
            : this(new SortedDictionary<string, BudgetEntry>(StringComparer.Ordinal), [], 0)
        {
        }

        private BudgetLedger(SortedDictionary<string, BudgetEntry> budgets, Dictionary<Guid, ReservationEntry> reservations, long sequence)
        {
            _budgets = budgets;
            _reservations = reservations;
            _sequence = sequence;
        }

        public BudgetLedger Clone() => new(new SortedDictionary<string, BudgetEntry>(_budgets, StringComparer.Ordinal), new(_reservations), _sequence);

        /// <summary>The reserved reservations, oldest first.</summary>
        public IEnumerable<BudgetReservation> Reserved()
            => _reservations.Values.Where(r => r.State == ReservationState.Reserved).OrderBy(r => r.Sequence).Select(r => r.Reservation);

        /// <summary>
        /// Checks <paramref name="reservation"/> after its attempt was found live, with <paramref name="decided"/>
        /// the result its decision would have, and inserts it with every absent budget when it fits. A line of
        /// another workflow's run budget that is absent is skipped: that run has no budget.
        /// </summary>
        public BudgetReserveResult Reserve(BudgetReservation reservation, GovernanceWriteResult? decided)
        {
            if (_reservations.ContainsKey(reservation.ReservationId))
            {
                return new BudgetReserveResult.AlreadyReserved();
            }
            if (BudgetReserveResult.RefusalOf(decided) is { } refused)
            {
                return refused;
            }
            var lines = reservation.Lines
                .Where(l => l.WorkflowId is not { } other || other == reservation.WorkflowId || _budgets.ContainsKey(l.BudgetKey))
                .OrderBy(l => l.BudgetKey, StringComparer.Ordinal)
                .ToList();
            foreach (var line in lines)
            {
                var budget = _budgets.GetValueOrDefault(line.BudgetKey) ?? new BudgetEntry(line, 0);
                if (budget.Terms.Unit != line.Unit)
                {
                    throw new ArgumentException(
                        $"Budget {line.BudgetKey} counts {budget.Terms.Unit}, and the reservation draws {line.Unit}.", nameof(reservation));
                }
                if (Row(line.BudgetKey, budget).Denial(reservation.Bound) is { } denial)
                {
                    return new BudgetReserveResult.Denied(line.BudgetKey, denial);
                }
            }
            foreach (var line in lines)
            {
                _budgets.TryAdd(line.BudgetKey, new BudgetEntry(line, 0));
            }
            _reservations.Add(
                reservation.ReservationId, new ReservationEntry(reservation with { Lines = lines, Decision = null }, ReservationState.Reserved, ++_sequence));
            return new BudgetReserveResult.Reserved();
        }

        public BudgetCloseResult Close(PendingBudget close)
        {
            var id = close is PendingBudget.Settle s ? s.ReservationId : ((PendingBudget.Release)close).ReservationId;
            if (!_reservations.TryGetValue(id, out var entry))
            {
                return BudgetCloseResult.NotFound;
            }
            var bound = entry.Reservation.Bound ?? 0;
            switch (close, entry.State)
            {
                case (PendingBudget.Settle settle, ReservationState.Reserved):
                    Charge(entry.Reservation, settle.Actual ?? bound);
                    break;
                case (PendingBudget.Settle settle, ReservationState.Reclaimed):
                    Charge(entry.Reservation, (settle.Actual ?? bound) - bound);
                    break;
                case (PendingBudget.Release, ReservationState.Reserved):
                    _reservations[id] = entry with { State = ReservationState.Released };
                    return BudgetCloseResult.Closed;
                default:
                    return BudgetCloseResult.AlreadyClosed;
            }
            _reservations[id] = entry with { State = ReservationState.Settled };
            return BudgetCloseResult.Closed;
        }

        public void Reclaim(Guid reservationId)
        {
            var entry = _reservations[reservationId];
            Charge(entry.Reservation, entry.Reservation.Bound ?? 0);
            _reservations[reservationId] = entry with { State = ReservationState.Reclaimed };
        }

        public BudgetSetResult Set(NewBudget terms)
        {
            if (!_budgets.TryGetValue(terms.BudgetKey, out var budget))
            {
                _budgets.Add(terms.BudgetKey, new BudgetEntry(terms, 0));
                return BudgetSetResult.Created;
            }
            if (budget.Terms.Unit != terms.Unit || budget.Terms.WorkflowId != terms.WorkflowId)
            {
                return BudgetSetResult.Conflict;
            }
            if (budget.Terms == terms)
            {
                return BudgetSetResult.Unchanged;
            }
            _budgets[terms.BudgetKey] = budget with { Terms = terms };
            return BudgetSetResult.Changed;
        }

        public BudgetRow? Read(string key) => _budgets.TryGetValue(key, out var budget) ? Row(key, budget) : null;

        /// <summary>Charges each reserved reservation of <paramref name="workflowId"/> at its bound, then deletes its reservations and run budgets.</summary>
        public void RemoveWorkflow(Guid workflowId)
        {
            foreach (var id in _reservations.Where(r => r.Value.State == ReservationState.Reserved && r.Value.Reservation.WorkflowId == workflowId).Select(r => r.Key).ToList())
            {
                Reclaim(id);
            }
            foreach (var key in _budgets.Where(b => b.Value.Terms.WorkflowId == workflowId).Select(b => b.Key).ToList())
            {
                _budgets.Remove(key);
            }
            foreach (var id in _reservations.Where(r => r.Value.Reservation.WorkflowId == workflowId).Select(r => r.Key).ToList())
            {
                _reservations.Remove(id);
            }
        }

        /// <summary>Moves every run-scoped budget of <paramref name="from"/> to <paramref name="to"/>, with its spend.</summary>
        public void MoveWorkflow(Guid from, Guid to)
        {
            foreach (var (key, budget) in _budgets.Where(b => b.Value.Terms.WorkflowId == from).ToList())
            {
                _budgets[key] = budget with { Terms = budget.Terms with { WorkflowId = to } };
            }
        }

        private BudgetRow Row(string key, BudgetEntry budget) => new()
        {
            BudgetKey = key,
            Mode = budget.Terms.Mode,
            Unit = budget.Terms.Unit,
            Limit = budget.Terms.Limit,
            Consumed = budget.Consumed,
            Reserved = ReservedOn(key),
            WorkflowId = budget.Terms.WorkflowId,
        };

        private long ReservedOn(string key) => (long)Int128.Min(
            _reservations.Values
                .Where(r => r.State == ReservationState.Reserved && r.Reservation.Lines.Any(l => l.BudgetKey == key))
                .Aggregate(Int128.Zero, (sum, r) => sum + (r.Reservation.Bound ?? 0)),
            long.MaxValue);

        /// <summary>
        /// Adds <paramref name="amount"/> to every budget of <paramref name="reservation"/> that still exists. A
        /// consumed that would pass the largest value stays at it, and nothing moves it from there.
        /// </summary>
        private void Charge(BudgetReservation reservation, long amount)
        {
            foreach (var line in reservation.Lines)
            {
                if (_budgets.TryGetValue(line.BudgetKey, out var budget) && budget.Consumed != long.MaxValue)
                {
                    _budgets[line.BudgetKey] = budget with { Consumed = (long)Int128.Min((Int128)budget.Consumed + amount, long.MaxValue) };
                }
            }
        }
    }

    private sealed record BudgetEntry(NewBudget Terms, long Consumed);

    private sealed record ReservationEntry(BudgetReservation Reservation, ReservationState State, long Sequence);

    private enum ReservationState
    {
        Reserved,
        Settled,
        Released,
        Reclaimed,
    }
}

/// <summary>A budget write buffered in an <see cref="InMemoryTransaction"/> until it commits, with the result it gave.</summary>
internal abstract record PendingBudget
{
    private PendingBudget()
    {
    }

    public sealed record Reserve(BudgetReservation Reservation, DateTimeOffset Now, BudgetReserveResult Result) : PendingBudget;

    public sealed record Settle(Guid ReservationId, long? Actual, BudgetCloseResult Result) : PendingBudget;

    public sealed record Release(Guid ReservationId, BudgetCloseResult Result) : PendingBudget;

    public sealed record Set(NewBudget Budget, BudgetSetResult Result) : PendingBudget;
}
