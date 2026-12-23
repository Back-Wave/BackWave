using System.Data.Common;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is ISignalInboxStore</c>, like
/// <see cref="IStateBlobStore"/>) that keeps the signals posted to a run and the run's wait decisions.
/// BackWave Agents posts every signal through <see cref="PostSignalAsync"/>, and a waiting slot decides
/// through <see cref="DecideAsync"/> whether it takes a signal, times out, or waits on. When a wait ends for
/// good, its run expires the signals on the wait key that no slot will take through
/// <see cref="ExpireSignalsAsync"/>. A slot that a disable
/// or a quarantine control holds writes its hold through <see cref="HoldAsync"/>, and a lift or a release
/// finds the holds of its control through <see cref="FindControlHoldsAsync"/>.
/// <para>
/// A signal is an insert-only fact. A wait decision, a claimed signal, a hold, or a timeout, is keyed by the
/// deciding slot's job id, not by its attempt, so every attempt of the slot reads the same decision back and
/// a signal is consumed at most once. A control hold passes the slot's consumed claim or timeout to the successor
/// that does the slot's work after the hold, and a denied claim stays with the slot that denied it. Signals, holds, and timeouts are deleted only with their workflow.
/// </para>
/// <para>
/// Every post, decision, and hold of one run is serialized on the run's inbox row: a row of its own, keyed by
/// the run, that each of these calls locks first. A SQL store never takes this lock on the workflow row, so
/// it never conflicts with the lock an append takes on the workflow row. A SQL store takes a signal's
/// sequence after it locks that row, so a run's sequence order is its commit order.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface ISignalInboxStore
{
    /// <summary>
    /// Posts a signal to a run, unless the run has ended, the run's inbox is full, or a signal with the same
    /// dedupe key was posted before. A signal that expired before any slot took it does not count as posted
    /// before: a post with its dedupe key stores the new signal in its place. A new signal, or a repeat of the
    /// same one, moves the delayed successor of every wait hold on the signal's wait key to
    /// <paramref name="now"/>, so the waiting slot runs.
    /// </summary>
    /// <param name="signal">The signal and the run and workflow it is for.</param>
    /// <param name="now">When the signal was received. A wait with a deadline counts only a signal received by it.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the signal and its wake commit or roll back with the caller's transaction,
    /// and the result is provisional. The run's inbox row stays locked until the commit. Call this before
    /// any other write to the run's rows in the transaction, its jobs and its workflow included, so that the
    /// locks are always taken in the same order and two posts cannot deadlock. A store whose
    /// <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c> rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="SignalPostResult.Posted"/> when this call stored the signal;
    /// <see cref="SignalPostResult.AlreadyPresent"/> when the run already has a signal with the same dedupe key
    /// that a slot took or that has not expired at <paramref name="now"/>, and the same wait key and payload
    /// (the wake runs again while that signal is unconsumed and has not expired);
    /// <see cref="SignalPostResult.Conflict"/> when that signal has another wait key or payload;
    /// <see cref="SignalPostResult.InboxFull"/> when the run already has
    /// <see cref="StoreBounds.MaxPendingSignalsPerRun"/> unconsumed signals that have not expired at
    /// <paramref name="now"/>; or
    /// <see cref="SignalPostResult.RunEnded"/> when the workflow is gone, was cancelled, or has no live member.
    /// Only <see cref="SignalPostResult.Posted"/> stores anything.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="signal"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The wait key or the dedupe key is empty or longer than <see cref="InboxSignal.MaxKeyLength"/>, the
    /// payload is larger than <see cref="StoreBounds.MaxSignalPayloadBytes"/>, or <paramref name="transaction"/>
    /// is not a transaction of this store. Nothing is stored.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<SignalPostResult> PostSignalAsync(
        SignalPost signal, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Decides what waiting slot <see cref="WaitRequest.SlotId"/> does, in one transaction of its own that
    /// commits before the slot writes any output. In order: return the signal the slot claimed before and did
    /// not deny, the hold it wrote before, or the timeout it got before; else, when the slot is not leased, decide nothing;
    /// else, when the slot has a pending cancel, report the run ended; else claim the lowest-sequence
    /// unconsumed signal on the wait key that was received by the deadline and has not expired; else, at or
    /// after the deadline, record a timeout for the slot; else append the successor and write a wait hold.
    /// When the successor exists already, appended by an earlier attempt of the slot, the decision moves it to
    /// the request's due time instead, in the same transaction, unless it has ended. A claim also records the
    /// signal's dedupe key under the run, so the key stays taken after the purge of the workflow that holds the
    /// signal, until the purge of the run's last workflow.
    /// </summary>
    /// <param name="request">The waiting slot, its wait key and deadline, and the successor to append when it holds.</param>
    /// <param name="now">The instant of the decision.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="WaitDecision.Claimed"/>, <see cref="WaitDecision.Held"/>, or <see cref="WaitDecision.TimedOut"/>;
    /// <see cref="WaitDecision.NotLive"/> when the slot has no earlier decision and is not leased (nothing is
    /// written); or <see cref="WaitDecision.RunEnded"/> when the workflow is gone, the slot has a pending
    /// cancel, or the workflow was cancelled before the hold (nothing is written).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">The wait key is empty or longer than <see cref="InboxSignal.MaxKeyLength"/>.</exception>
    /// <exception cref="InvalidOperationException">The store rejected the successor for a reason other than a cancelled workflow.</exception>
    ValueTask<WaitDecision> DecideAsync(WaitRequest request, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Holds the run at slot <see cref="ControlHoldRequest.SlotId"/> for a disable or a quarantine control,
    /// in one transaction of its own unless <paramref name="transaction"/> is supplied. In order: return the
    /// hold the slot wrote before, whatever its reason; else, when the slot is not leased by the request's
    /// attempt with an unexpired lease, hold nothing; else, when the slot has a pending cancel, report the run
    /// ended; else append the successor and write a hold with the request's reason and control. A signal the
    /// slot claimed before and did not deny, or a timeout it got before, passes to the successor in the same
    /// transaction, so the successor decides it when it runs the slot's work after the hold, and no node runs on
    /// it while the run is held. When the successor exists already, appended by an earlier attempt of the slot
    /// before it died or lost its lease, the hold moves it to the request's due time instead, in the same
    /// transaction, so no worker takes it while the run is held. It is gated on the holding slot, which is leased, so it has not
    /// started; one that an operator cancelled stays cancelled. A post never moves the successor of such a
    /// hold. Only a lift or a release of its control does.
    /// </summary>
    /// <param name="request">The holding slot, its successor, and the control that holds it.</param>
    /// <param name="now">The instant of the hold.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the hold and its successor commit or roll back with the caller's transaction,
    /// and the result is provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is
    /// <c>false</c> rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="WaitDecision.Held"/> with the new or earlier hold; <see cref="WaitDecision.NotLive"/> when the
    /// slot has no earlier hold and is not leased by the request's attempt with an unexpired lease; or
    /// <see cref="WaitDecision.RunEnded"/> when the workflow is gone, the slot has a pending cancel, or the
    /// workflow was cancelled before the hold. Only a new hold writes anything.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The reason is <see cref="HoldReason.Wait"/>, or
    /// <paramref name="transaction"/> is not a transaction of this store.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    /// <exception cref="InvalidOperationException">The store rejected the successor for a reason other than a cancelled workflow.</exception>
    ValueTask<WaitDecision> HoldAsync(
        ControlHoldRequest request, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the signal that slot <paramref name="slotId"/> claimed as <see cref="SignalDisposition.Denied"/>,
    /// after the slot's sender check refused it, in one transaction of its own unless
    /// <paramref name="transaction"/> is supplied. In order: when the slot denied the signal before, return
    /// <see cref="SignalDenyResult.Denied"/>; else, when the slot is not leased, deny nothing; else, when the
    /// signal is not the slot's <see cref="SignalDisposition.Consumed"/> claim, deny nothing; else set the
    /// disposition. A denied signal stays claimed by the slot, so no slot takes it again, a hold does not pass it
    /// to the successor, and <see cref="DecideAsync"/> no longer returns it: the slot's next decision claims the
    /// next signal, times out, or holds.
    /// </summary>
    /// <param name="workflowId">The workflow (segment) of the slot.</param>
    /// <param name="slotId">The slot that claimed the signal.</param>
    /// <param name="signalId">The claimed signal.</param>
    /// <param name="now">The instant of the denial.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the denial commits or rolls back with the caller's transaction, and the result
    /// is provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c>
    /// rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="SignalDenyResult.Denied"/> when the signal is now or was already denied by the slot;
    /// <see cref="SignalDenyResult.NotLive"/> when the slot is not leased; or
    /// <see cref="SignalDenyResult.NotClaimed"/> when the signal is not the slot's consumed claim. Only a new
    /// denial writes anything.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="transaction"/> is not a transaction of this store.</exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<SignalDenyResult> DenySignalAsync(
        Guid workflowId, Guid slotId, Guid signalId, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the signals on a wait key that no slot will take: expires, at <paramref name="now"/>, every signal
    /// of run <paramref name="runId"/> on <paramref name="waitKey"/>, in every workflow of the run, whose sequence
    /// is at most <paramref name="throughSequence"/>, that no slot claimed, and that has not expired at
    /// <paramref name="now"/>. It runs in one transaction of its own unless <paramref name="transaction"/> is
    /// supplied, under the run's inbox row. An expired signal is never claimed, does not count toward
    /// <see cref="StoreBounds.MaxPendingSignalsPerRun"/>, and a post with its dedupe key stores a new signal in its
    /// place. A claimed or denied signal, a signal past <paramref name="throughSequence"/>, a signal on another key
    /// or of another run, and a signal that expired before stay as they are, and nothing is woken.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="waitKey">The wait key whose unclaimed signals expire.</param>
    /// <param name="throughSequence">
    /// The highest <see cref="InboxSignal.Sequence"/> that expires, so a signal posted after the caller read the
    /// inbox stays.
    /// </param>
    /// <param name="now">The instant of the expiry.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the expiry commits or rolls back with the caller's transaction, and the result
    /// is provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c>
    /// rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many signals this call expired: 0 when none was pending.</returns>
    /// <exception cref="ArgumentException">
    /// The wait key is empty or longer than <see cref="InboxSignal.MaxKeyLength"/>, or
    /// <paramref name="transaction"/> is not a transaction of this store.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<int> ExpireSignalsAsync(
        Guid runId, string waitKey, long throughSequence, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of the holds that <paramref name="controlId"/> wrote, in every workflow, whose successor
    /// still waits: it is Scheduled or AwaitingParent and due after <paramref name="now"/>. The page is in a
    /// total order on the deciding slot's id that the store defines and keeps the same across pages.
    /// </summary>
    /// <param name="controlId">The disable or quarantine control.</param>
    /// <param name="now">A successor due at or before this instant no longer waits.</param>
    /// <param name="after">The deciding slot id of the last hold of the previous page, or null for the first page.</param>
    /// <param name="limit">
    /// The largest page to return, at least 1. A larger value than <see cref="StoreBounds.MaxMonitorPageSize"/>
    /// is clamped down to it.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Up to <paramref name="limit"/> holds after <paramref name="after"/>; empty past the last.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<IReadOnlyList<RunHold>> FindControlHoldsAsync(
        Guid controlId, DateTimeOffset now, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Reads every signal posted to a workflow, in sequence order.</summary>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The workflow's signals, consumed or not; empty when it has none or is gone.</returns>
    ValueTask<IReadOnlyList<InboxSignal>> ListSignalsAsync(Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>Reads the signals posted to a run on one wait key, in every workflow of the run, in sequence order.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="waitKey">The wait key whose signals are read.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The run's signals on the wait key, consumed or not; empty when it has none.</returns>
    /// <exception cref="ArgumentException">The wait key is empty or longer than <see cref="InboxSignal.MaxKeyLength"/>.</exception>
    ValueTask<IReadOnlyList<InboxSignal>> ListRunSignalsAsync(Guid runId, string waitKey, CancellationToken cancellationToken = default);

    /// <summary>Reads every hold a workflow's slots wrote, in the order they were written.</summary>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The workflow's holds; empty when it has none or is gone.</returns>
    ValueTask<IReadOnlyList<RunHold>> ListHoldsAsync(Guid workflowId, CancellationToken cancellationToken = default);
}

/// <summary>A signal to post to a run.</summary>
public sealed record SignalPost
{
    /// <summary>The run. The dedupe key is unique per run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The workflow (segment) of the run that receives the signal.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The signal's own id.</summary>
    public required Guid SignalId { get; init; }

    /// <summary>What the signal answers: the key a waiting slot waits on. Compared ordinally.</summary>
    public required string WaitKey { get; init; }

    /// <summary>The sender's key for this signal. A repeat with the same key is the same signal.</summary>
    public required string DedupeKey { get; init; }

    /// <summary>The signal's content.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>Who the poster says sent the signal, or null.</summary>
    public string? Sender { get; init; }

    /// <summary>When the signal stops counting, or null when it never does.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>A signal as stored in a run's inbox.</summary>
public sealed record InboxSignal
{
    /// <summary>The longest wait key or dedupe key a store accepts, in characters.</summary>
    public const int MaxKeyLength = 128;

    /// <summary>The store's order of the signal: a later post has a higher sequence.</summary>
    public required long Sequence { get; init; }

    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The workflow (segment) that holds the signal.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The signal's own id.</summary>
    public required Guid SignalId { get; init; }

    /// <summary>The key a waiting slot waits on.</summary>
    public required string WaitKey { get; init; }

    /// <summary>The sender's key for this signal.</summary>
    public required string DedupeKey { get; init; }

    /// <summary>The SHA-256 of <see cref="Payload"/>.</summary>
    public required ReadOnlyMemory<byte> PayloadHash { get; init; }

    /// <summary>The signal's content.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>Who the poster said sent the signal, or null.</summary>
    public string? Sender { get; init; }

    /// <summary>When the store received the signal.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>When the signal stops counting, or null.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The slot that claimed the signal, or null while it is pending.</summary>
    public Guid? ConsumedBy { get; init; }

    /// <summary>What the claiming slot did with the signal, or null while it is pending.</summary>
    public SignalDisposition? Disposition { get; init; }

    /// <summary>When the signal was claimed, or null while it is pending.</summary>
    public DateTimeOffset? ConsumedAt { get; init; }
}

/// <summary>What a claiming slot did with a signal.</summary>
public enum SignalDisposition
{
    /// <summary>The slot took the signal and passed it to its node.</summary>
    Consumed,

    /// <summary>The slot took the signal, and its sender check refused it, so no node received it.</summary>
    Denied,
}

/// <summary>The result of <see cref="ISignalInboxStore.DenySignalAsync"/>.</summary>
public enum SignalDenyResult
{
    /// <summary>The signal is denied: by this call, or by an earlier one of the same slot.</summary>
    Denied,

    /// <summary>The signal is not the slot's consumed claim. Nothing changed.</summary>
    NotClaimed,

    /// <summary>The slot is not leased. Nothing changed.</summary>
    NotLive,
}

/// <summary>The result of <see cref="ISignalInboxStore.PostSignalAsync"/>.</summary>
public enum SignalPostResult
{
    /// <summary>This call stored the signal and woke the slots that wait on its key.</summary>
    Posted,

    /// <summary>The run already has this signal: the same dedupe key, wait key, and payload. The wake ran again.</summary>
    AlreadyPresent,

    /// <summary>The run already has a signal with this dedupe key and another wait key or payload. Nothing changed.</summary>
    Conflict,

    /// <summary>The run already has the most unconsumed signals it may hold. Nothing changed.</summary>
    InboxFull,

    /// <summary>The workflow is gone, was cancelled, or has no live member. Nothing changed.</summary>
    RunEnded,
}

/// <summary>What a waiting slot asks <see cref="ISignalInboxStore.DecideAsync"/>.</summary>
public sealed record WaitRequest
{
    /// <summary>The workflow (segment) of the waiting slot.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The waiting slot. Its decision is keyed by this id.</summary>
    public required Guid SlotId { get; init; }

    /// <summary>The key the slot waits on.</summary>
    public required string WaitKey { get; init; }

    /// <summary>
    /// The slot that runs next when the slot holds: due at the deadline, or far in the future, and gated
    /// on the waiting slot. A post moves it to now.
    /// </summary>
    public required NewJob Successor { get; init; }

    /// <summary>When the wait times out, or null when it never does.</summary>
    public DateTimeOffset? Deadline { get; init; }
}

/// <summary>What a slot asks <see cref="ISignalInboxStore.HoldAsync"/> when a control holds the run.</summary>
public sealed record ControlHoldRequest
{
    /// <summary>The workflow (segment) of the holding slot.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The holding slot. Its decision is keyed by this id.</summary>
    public required Guid SlotId { get; init; }

    /// <summary>
    /// The attempt of the holding slot that asks. The hold holds nothing unless the slot is leased by this attempt
    /// and its lease has not expired, so a stale attempt never moves a claim or a timeout away from a later one.
    /// </summary>
    public required int Attempt { get; init; }

    /// <summary>
    /// The slot that runs next when the hold is released: due far in the future, and gated on the holding
    /// slot. A lift or a release of the control moves it to now.
    /// </summary>
    public required NewJob Successor { get; init; }

    /// <summary><see cref="HoldReason.Paused"/> for a disable, or <see cref="HoldReason.Quarantined"/> for a quarantine.</summary>
    public required HoldReason Reason { get; init; }

    /// <summary>The control that holds the run.</summary>
    public required Guid ControlId { get; init; }
}

/// <summary>
/// What a waiting or held slot does, as <see cref="ISignalInboxStore.DecideAsync"/> or
/// <see cref="ISignalInboxStore.HoldAsync"/> decided it.
/// </summary>
public abstract record WaitDecision
{
    private WaitDecision()
    {
    }

    /// <summary>The slot claimed <see cref="Signal"/>, now or on an earlier attempt, or a control hold passed it the claim, and has not denied it.</summary>
    /// <param name="Signal">The claimed signal.</param>
    public sealed record Claimed(InboxSignal Signal) : WaitDecision;

    /// <summary>The slot holds, now or since an earlier attempt: its successor waits for a signal or the deadline.</summary>
    /// <param name="Hold">The hold.</param>
    public sealed record Held(RunHold Hold) : WaitDecision;

    /// <summary>
    /// The deadline had passed and no signal counted, now or on an earlier attempt, or a control hold passed the
    /// slot the timeout. A signal that comes later never changes it.
    /// </summary>
    public sealed record TimedOut : WaitDecision;

    /// <summary>The slot has no earlier decision and is not leased, so it decides nothing. Nothing was written.</summary>
    public sealed record NotLive : WaitDecision;

    /// <summary>The workflow is gone or was cancelled, or the slot has a pending cancel. Nothing was written.</summary>
    public sealed record RunEnded : WaitDecision;
}

/// <summary>A hold: a slot's decision that the run waits, with the delayed successor that runs when it is released.</summary>
public sealed record RunHold
{
    /// <summary>The workflow (segment) of the deciding slot.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>The slot that decided to hold.</summary>
    public required Guid DecidingSlotId { get; init; }

    /// <summary>The delayed successor that runs when the hold is released or its deadline comes.</summary>
    public required Guid SuccessorJobId { get; init; }

    /// <summary>Why the run waits.</summary>
    public required HoldReason Reason { get; init; }

    /// <summary>The key a wait hold waits on, or null for another reason.</summary>
    public string? WaitKey { get; init; }

    /// <summary>The control that paused or quarantined the run, or null for a wait.</summary>
    public Guid? ControlId { get; init; }

    /// <summary>When the successor is due without a release, or null when it never is.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>When the slot decided to hold.</summary>
    public required DateTimeOffset DecidedAt { get; init; }
}

/// <summary>Why a run waits.</summary>
public enum HoldReason
{
    /// <summary>The run waits for a signal on a wait key.</summary>
    Wait,

    /// <summary>A disable control paused the run.</summary>
    Paused,

    /// <summary>A quarantine control froze the run.</summary>
    Quarantined,

    /// <summary>A budget had too little left for the run's next governed effect. A change of the budget resumes it.</summary>
    BudgetExhausted,
}
