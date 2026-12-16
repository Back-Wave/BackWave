namespace BackWave.Torture;

/// <summary>
/// Torture oracle identifiers — the InvariantId family ported to quiescent/journal form (issue
/// 0200), plus the client-observation checks only a live-adapter run can express.
/// </summary>
internal static class TortureInvariant
{
    // End-state + Transition Log audit (store-side).
    public const string LegalInitialState = "LegalInitialState";
    public const string LegalTransition = "LegalTransition";
    public const string AttemptMonotonic = "AttemptMonotonic";
    public const string AttemptCeiling = "AttemptCeiling";
    public const string TerminalStable = "TerminalStable";
    public const string TerminalTimestamp = "TerminalTimestamp";
    public const string LeaseOwnerCleared = "LeaseOwnerCleared";
    public const string LeaseOwnerPresent = "LeaseOwnerPresent";
    public const string QuarantineNotExecuted = "QuarantineNotExecuted";
    public const string NoAwaitingParentOrphan = "NoAwaitingParentOrphan";
    public const string CancelProvenance = "CancelProvenance";
    public const string DrainLiveness = "DrainLiveness";
    public const string DuplicateTagRows = "DuplicateTagRows";
    public const string DuplicateEdgeRows = "DuplicateEdgeRows";

    /// <summary>
    /// Two Transition Log rows share a position. An Observer reads past its cursor in position order, so it
    /// delivers only one of them. Checked only for an adapter that numbers positions itself (SQLite).
    /// </summary>
    public const string DuplicateTransitionPosition = "DuplicateTransitionPosition";

    // Client-side observation journal cross-checks.
    public const string NoDoubleExecution = "NoDoubleExecution";
    public const string NoOverlap = "NoOverlap";
    public const string OutcomeProvenance = "OutcomeProvenance";
    public const string SlotDoubleRelease = "SlotDoubleRelease";
    public const string ConcurrencyLimit = "ConcurrencyLimit";
    public const string DuplicateEnqueueAccepted = "DuplicateEnqueueAccepted";
    public const string DuplicateWorkflowAccepted = "DuplicateWorkflowAccepted";
    public const string EnqueueDurability = "EnqueueDurability";
    public const string TagDurability = "TagDurability";
    public const string RawStoreException = "RawStoreException";

    /// <summary>
    /// A claim leased a job whose due time was after the claim's now. A reschedule can move a due time
    /// later while a claim runs, so a claim that picks a row from one read and locks it in another
    /// must check the due time again where it locks.
    /// </summary>
    public const string ClaimedBeforeDue = "ClaimedBeforeDue";

    /// <summary>
    /// A reschedule returned Rescheduled while the journal proves the job was Leased for the whole call.
    /// A Leased job is not waiting, so its due time must not move and the call must return NotReschedulable.
    /// </summary>
    public const string ReschedulePlacedInLease = "ReschedulePlacedInLease";

    /// <summary>
    /// A claim that began after a reschedule returned leased the job before the new due time, and the
    /// journal proves nothing else moved that due time in between. The store said Rescheduled but the job
    /// ran on its old due time.
    /// </summary>
    public const string ClaimedBeforeRescheduledDue = "ClaimedBeforeRescheduledDue";

    /// <summary>
    /// A production fail-stop trigger fired: an adapter raised <c>InvariantViolationException</c>, which in
    /// production takes the worker group out of service. The finding names the tripped
    /// <c>InvariantTrigger</c>, so the ledger says which invariant broke and not merely that one did.
    /// </summary>
    public const string HaltTriggerFired = "HaltTriggerFired";

    /// <summary>
    /// The Degrade half of the same vocabulary: a site detected a state its invariants forbid, counted it
    /// and carried on down its benign branch. Nothing is thrown and no adapter site holds a logger, so
    /// <see cref="DegradeWatch"/> reads the <c>backwave.invariant.violations</c> counter for it. Degrading
    /// keeps a production node in service; it does not make the state legal, and the suite has no benign
    /// branch - the finding names the tripped <c>InvariantTrigger</c> just as the halt one does.
    /// </summary>
    public const string DegradeTriggerFired = "DegradeTriggerFired";
    public const string ClientCrash = "ClientCrash";
}

/// <summary>The run phase a finding was detected in - a mid-run hit and a post-drain hit differ.</summary>
internal static class TorturePhase
{
    public const string Workload = "workload";
    public const string Drain = "drain";
    public const string PostDrain = "post-drain";
}

/// <summary>One confirmed oracle violation — a torture failure is always a bug, never noise.</summary>
internal sealed record TortureViolation(string Invariant, string Message, Guid? JobId = null)
{
    /// <summary>When the sink recorded it (UTC) - a mid-run finding sits near its cause in the journal.</summary>
    public DateTimeOffset DetectedAt { get; init; }

    /// <summary>Which phase found it: workload (mid-run pass), drain, or post-drain.</summary>
    public string Phase { get; init; } = TorturePhase.PostDrain;
}

/// <summary>
/// One phase's collecting sink. The mid-run pass writes findings while the synthetic clients are
/// still running, so the list is locked; every finding is stamped with the phase and the instant it
/// was found on the way in, which costs the call sites nothing.
/// </summary>
internal sealed class ViolationSink(string phase)
{
    private readonly object _gate = new();
    private readonly List<TortureViolation> _violations = [];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _violations.Count;
            }
        }
    }

    public void Add(TortureViolation violation)
    {
        var stamped = violation with { DetectedAt = DateTimeOffset.UtcNow, Phase = phase };
        lock (_gate)
        {
            _violations.Add(stamped);
        }
    }

    public void AddRange(IEnumerable<TortureViolation> violations)
    {
        foreach (var violation in violations)
        {
            Add(violation);
        }
    }

    public IReadOnlyList<TortureViolation> Snapshot()
    {
        lock (_gate)
        {
            return [.. _violations];
        }
    }
}
