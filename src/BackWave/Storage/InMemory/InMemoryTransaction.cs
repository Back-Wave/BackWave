using System.Data;
using System.Data.Common;

namespace BackWave.Storage.InMemory;

/// <summary>
/// The in-memory store's transactional-enqueue scope. Enqueues and reschedules buffer here and become
/// visible atomically on <see cref="Commit"/>. A rollback, explicit or by disposing without a commit,
/// means they never happened: the jobs never existed and no due time moved, with no trace.
/// </summary>
public sealed class InMemoryTransaction : DbTransaction
{
    private readonly List<(NewJob Job, DateTimeOffset Now)> _pending = [];
    private readonly List<(WorkflowDefinition Def, DateTimeOffset Now)> _pendingWorkflows = [];
    private readonly List<PendingReschedule> _pendingReschedules = [];
    private readonly List<PendingStateBlob> _pendingStateBlobs = [];
    private readonly List<PendingRunIndex> _pendingRunIndexes = [];
    private readonly List<PendingSignal> _pendingSignals = [];
    private readonly List<PendingControl> _pendingControls = [];
    private readonly List<PendingHold> _pendingHolds = [];
    private readonly List<PendingDenial> _pendingDenials = [];
    private readonly List<PendingExpiry> _pendingExpiries = [];
    private readonly List<PendingGovernance> _pendingGovernance = [];
    private readonly List<PendingBudget> _pendingBudgets = [];
    private readonly List<PendingContinuation> _pendingContinuations = [];
    private bool _completed;

    internal InMemoryTransaction(InMemoryJobStore store) => Store = store;

    internal InMemoryJobStore Store { get; }

    /// <inheritdoc/>
    public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;

    /// <inheritdoc/>
    protected override DbConnection? DbConnection => null;

    internal bool HasPending(Guid jobId) => FindPending(jobId) is not null;

    /// <summary>Every buffered job, plain or a workflow member, in the order buffered.</summary>
    internal IEnumerable<NewJob> PendingJobs
        => _pending.Select(p => p.Job).Concat(_pendingWorkflows.SelectMany(w => w.Def.Members));

    /// <summary>The job buffered under <paramref name="jobId"/>, plain or a workflow member; null when none is.</summary>
    internal NewJob? FindPending(Guid jobId) => PendingJobs.FirstOrDefault(j => j.JobId == jobId);

    internal bool HasPendingWorkflow(Guid workflowId) => _pendingWorkflows.Any(w => w.Def.WorkflowId == workflowId);

    internal void AddPending(NewJob job, DateTimeOffset now)
    {
        ThrowIfCompleted();
        _pending.Add((job, now));
    }

    internal void AddPendingWorkflow(WorkflowDefinition def, DateTimeOffset now)
    {
        ThrowIfCompleted();
        _pendingWorkflows.Add((def, now));
    }

    internal void AddPendingReschedule(PendingReschedule reschedule)
    {
        ThrowIfCompleted();
        _pendingReschedules.Add(reschedule);
    }

    internal bool HasPendingStateBlob(Guid workflowId, string address)
        => _pendingStateBlobs.Any(b => b.WorkflowId == workflowId && b.Address == address);

    internal void AddPendingStateBlob(PendingStateBlob blob)
    {
        ThrowIfCompleted();
        _pendingStateBlobs.Add(blob);
    }

    internal void AddPendingRunIndex(PendingRunIndex run)
    {
        ThrowIfCompleted();
        _pendingRunIndexes.Add(run);
    }

    internal IReadOnlyList<PendingSignal> PendingSignals => _pendingSignals;

    internal void AddPendingSignal(PendingSignal signal)
    {
        ThrowIfCompleted();
        _pendingSignals.Add(signal);
    }

    internal IReadOnlyList<PendingControl> PendingControls => _pendingControls;

    internal void AddPendingControl(PendingControl control)
    {
        ThrowIfCompleted();
        _pendingControls.Add(control);
    }

    internal IReadOnlyList<PendingHold> PendingHolds => _pendingHolds;

    internal void AddPendingHold(PendingHold hold)
    {
        ThrowIfCompleted();
        _pendingHolds.Add(hold);
    }

    internal IReadOnlyList<PendingDenial> PendingDenials => _pendingDenials;

    internal void AddPendingDenial(PendingDenial denial)
    {
        ThrowIfCompleted();
        _pendingDenials.Add(denial);
    }

    internal void AddPendingExpiry(PendingExpiry expiry)
    {
        ThrowIfCompleted();
        _pendingExpiries.Add(expiry);
    }

    internal IReadOnlyList<PendingGovernance> PendingGovernance => _pendingGovernance;

    /// <summary>
    /// Buffers a governance write. <paramref name="create"/> runs only when the transaction is still open, so a
    /// write into a finished transaction takes no sequence it would never give back.
    /// </summary>
    internal void AddPendingGovernance(Func<PendingGovernance> create)
    {
        ThrowIfCompleted();
        _pendingGovernance.Add(create());
    }

    internal IReadOnlyList<PendingBudget> PendingBudgets => _pendingBudgets;

    internal void AddPendingBudget(PendingBudget budget)
    {
        ThrowIfCompleted();
        _pendingBudgets.Add(budget);
    }

    internal bool HasPendingContinuation(Guid from) => _pendingContinuations.Any(c => c.Continuation.From == from);

    internal void AddPendingContinuation(PendingContinuation continuation)
    {
        ThrowIfCompleted();
        _pendingContinuations.Add(continuation);
    }

    /// <inheritdoc/>
    public override void Commit()
    {
        ThrowIfCompleted();
        Store.CommitTransaction(_pending, _pendingWorkflows, _pendingReschedules, PendingJobs, _pendingStateBlobs, _pendingRunIndexes, _pendingSignals, _pendingControls, _pendingHolds, _pendingDenials, _pendingExpiries, _pendingGovernance, _pendingBudgets, _pendingContinuations);
        _completed = true;
        _pending.Clear();
        _pendingWorkflows.Clear();
        _pendingReschedules.Clear();
        _pendingStateBlobs.Clear();
        _pendingRunIndexes.Clear();
        _pendingSignals.Clear();
        _pendingControls.Clear();
        _pendingHolds.Clear();
        _pendingDenials.Clear();
        _pendingExpiries.Clear();
        _pendingGovernance.Clear();
        _pendingBudgets.Clear();
        _pendingContinuations.Clear();
    }

    /// <inheritdoc/>
    public override void Rollback()
    {
        ThrowIfCompleted();
        Store.CloseGovernanceSequences(_pendingGovernance);
        _completed = true;
        _pending.Clear();
        _pendingWorkflows.Clear();
        _pendingReschedules.Clear();
        _pendingStateBlobs.Clear();
        _pendingRunIndexes.Clear();
        _pendingSignals.Clear();
        _pendingControls.Clear();
        _pendingHolds.Clear();
        _pendingDenials.Clear();
        _pendingExpiries.Clear();
        _pendingGovernance.Clear();
        _pendingBudgets.Clear();
        _pendingContinuations.Clear();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed)
        {
            Rollback();
        }
        base.Dispose(disposing);
    }

    private void ThrowIfCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException("This transaction has already been committed or rolled back.");
        }
    }
}

/// <summary>
/// One reschedule buffered in an <see cref="InMemoryTransaction"/> until it commits. <paramref name="Seen"/>
/// is the committed job as the call saw it, so the commit can tell whether it changed in between; null for
/// a job enqueued earlier in the same transaction.
/// </summary>
internal readonly record struct PendingReschedule(
    Guid JobId, DateTimeOffset DueTime, string Actor, DateTimeOffset Now, JobRecord? Seen);

/// <summary>One state blob put buffered in an <see cref="InMemoryTransaction"/> until it commits.</summary>
internal readonly record struct PendingStateBlob(Guid WorkflowId, string Address, byte[] Content);

/// <summary>One run's index rows buffered in an <see cref="InMemoryTransaction"/> until it commits.</summary>
internal readonly record struct PendingRunIndex(Guid WorkflowId, RunAttribute[] Attributes, RunSummaryValues? Summary, DateTimeOffset Now);

/// <summary>
/// One signal post buffered in an <see cref="InMemoryTransaction"/> until it commits, with what it decided,
/// the inbox version it saw, and each waiting slot it wakes as the call saw it.
/// </summary>
internal sealed record PendingSignal(
    SignalPost Signal, byte[] Hash, DateTimeOffset Now, SignalPostResult Result, long InboxVersion, JobRecord[] Wakes);

/// <summary>
/// One control hold buffered in an <see cref="InMemoryTransaction"/> until it commits, with the inbox version
/// it saw and the holding slot as the call saw it.
/// </summary>
internal sealed record PendingHold(ControlHoldRequest Request, DateTimeOffset Now, long InboxVersion, JobRecord Slot);

/// <summary>
/// One signal denial buffered in an <see cref="InMemoryTransaction"/> until it commits, with the inbox version
/// it saw and the denying slot as the call saw it.
/// </summary>
internal sealed record PendingDenial(Guid WorkflowId, Guid SlotId, Guid SignalId, long InboxVersion, JobRecord Slot);

/// <summary>
/// One signal expiry buffered in an <see cref="InMemoryTransaction"/> until it commits, with the signals it
/// expires as the call saw them.
/// </summary>
internal sealed record PendingExpiry(Guid RunId, string WaitKey, long ThroughSequence, DateTimeOffset Now, IReadOnlySet<Guid> SignalIds);

/// <summary>A control write buffered in a transaction: an apply or a lift.</summary>
internal abstract record PendingControl
{
    private PendingControl()
    {
    }

    public sealed record Apply(NewControl Control, DateTimeOffset Now) : PendingControl;

    public sealed record Lift(Guid ControlId, string Actor, DateTimeOffset Now) : PendingControl;
}

/// <summary>A governance write buffered in a transaction: a decision, an append, or a hold placed or released.</summary>
internal abstract record PendingGovernance
{
    private PendingGovernance()
    {
    }

    public sealed record Decision(GovernanceRecord Record, DateTimeOffset Now, long Sequence) : PendingGovernance;

    /// <summary>An append, with the sequence each record took, or null for a repeat.</summary>
    public sealed record Append(IReadOnlyList<GovernanceRecord> Records, DateTimeOffset Now, IReadOnlyList<long?> Sequences) : PendingGovernance;

    public sealed record PlaceHold(GovernanceHold Hold, DateTimeOffset Now) : PendingGovernance;

    public sealed record ReleaseHold(Guid HoldId, string Actor, DateTimeOffset Now) : PendingGovernance;
}
