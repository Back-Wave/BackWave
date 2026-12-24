using System.Data.Common;
using System.Text;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IAgentControlStore</c>, like
/// <see cref="IRunIndexStore"/>) that keeps the operator controls of BackWave Agents and one control epoch.
/// <para>
/// A control is a row that applies one verb at one scope. Every apply and every lift moves the epoch on by
/// one, in the same transaction, and the row it applies records the epoch it moved to. A process can then
/// read the epoch alone to learn whether its copy of the active controls is current. Control rows are
/// operator configuration: deleting a workflow never deletes them. <see cref="DeleteOrphanedControlsAsync"/>
/// deletes the run rows whose run is gone, and the execution rows whose job is gone and whose run, when they
/// name one, is gone too. A store that implements this interface also
/// implements <see cref="IRunIndexStore"/> and <see cref="IGovernanceAuditStore"/>.
/// </para>
/// <para>
/// Every apply and lift that changes a row also writes, in its transaction, a
/// <see cref="GovernanceRecordKind.ControlChange"/> record built by <see cref="ControlChangeRecords.Of"/>, with
/// the epoch it moved to. An apply with an <see cref="NewControl.AuditHold"/> places a governance hold with the
/// control's id, and the lift releases it.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IAgentControlStore
{
    /// <summary>
    /// Writes <paramref name="control"/> as an active row, moves the epoch on by one, writes its
    /// <see cref="GovernanceRecordKind.ControlChange"/> record, places its audit hold when it has one, and
    /// enqueues <paramref name="job"/>, all in one transaction. A repeat of the same control id is harmless.
    /// </summary>
    /// <param name="control">The control. Its id is the caller's, so a retry of the same apply writes nothing new.</param>
    /// <param name="job">A job to enqueue with the row, or null. Not enqueued when the result is not <see cref="ControlApplyResult.Applied"/>.</param>
    /// <param name="now">The instant the row records as its creation time.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the row, the epoch, and the job commit or roll back with the caller's
    /// transaction, and the result is provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/>
    /// is <c>false</c> rejects a non-null transaction. Apply the control before the transaction writes to any job or
    /// workflow. An apply or a lift after such a write can deadlock with a store write that checks the controls
    /// before it locks that job or workflow, such as <see cref="CancelJobWhileActiveAsync"/>, and the database then
    /// aborts one of them.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="ControlApplyResult.Applied"/> when the row was written; <see cref="ControlApplyResult.AlreadyPresent"/>
    /// when a row with this id and the same content exists; <see cref="ControlApplyResult.Conflict"/> when a
    /// row with this id has other content. Only <see cref="ControlApplyResult.Applied"/> moves the epoch.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="control"/> names a <see cref="NewControl.RunId"/> or a <see cref="NewControl.ChildRunId"/> at a
    /// scope other than the execution level,
    /// its change record or its audit hold breaks a bound of <see cref="IGovernanceAuditStore"/>, or
    /// <paramref name="transaction"/> is not a transaction of this store. Nothing is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<ControlApplyResult> ApplyControlAsync(
        NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an active control lifted by <paramref name="actor"/>, moves the epoch on by one, writes its
    /// <see cref="GovernanceRecordKind.ControlChange"/> record, releases its audit hold when it has one, and
    /// enqueues <paramref name="job"/>, all in one transaction.
    /// </summary>
    /// <param name="controlId">The control to lift.</param>
    /// <param name="actor">Who lifts it.</param>
    /// <param name="job">A job to enqueue with the lift, or null. Not enqueued when the result is not <see cref="ControlLiftResult.Lifted"/>.</param>
    /// <param name="now">The instant the row records as its lift time.</param>
    /// <param name="transaction">
    /// Optional, as in <see cref="ApplyControlAsync"/>, and in the same order: lift the control before the transaction
    /// writes to any job or workflow.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="ControlLiftResult.Lifted"/>, or <see cref="ControlLiftResult.AlreadyLifted"/> or
    /// <see cref="ControlLiftResult.NotFound"/>, which change nothing and leave the epoch where it is.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="transaction"/> is not a transaction of this store.</exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<ControlLiftResult> LiftControlAsync(
        Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves job <paramref name="jobId"/> to <paramref name="now"/>, as <see cref="IJobStore.RescheduleAsync"/> does,
    /// with the audit record naming <paramref name="actor"/>, but only while control <paramref name="controlId"/> is
    /// active, in one transaction. The check and the move are one write against the lift: a lift that commits first
    /// leaves the job as it is, and a lift that commits after the check takes effect after the move. A store can make
    /// a lift in flight wait for the check, or order the check first. The call takes no caller transaction, because
    /// the check and the move must commit as one write of their own. The sweep of a drain wakes the waiting slots of the runs it covers through this call, so a
    /// sweep that pauses past the drain's lift wakes no slot that holds or waits after it.
    /// </summary>
    /// <param name="controlId">The control the wake serves.</param>
    /// <param name="jobId">The job to move.</param>
    /// <param name="actor">Who wakes it; recorded in the audit log.</param>
    /// <param name="now">The current instant: the job's new due time and the audit timestamp.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="ControlWakeResult.Woken"/> when a Scheduled or AwaitingParent job got the new due time;
    /// <see cref="ControlWakeResult.NotWaiting"/> when the job is absent, leased, or terminal; or
    /// <see cref="ControlWakeResult.ControlEnded"/> when the control is lifted or has no row. Only
    /// <see cref="ControlWakeResult.Woken"/> writes anything.
    /// </returns>
    ValueTask<ControlWakeResult> WakeWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks workflow <paramref name="workflowId"/> cancelled, as <see cref="IJobStore.MarkWorkflowCancelledAsync"/>
    /// does, but only while control <paramref name="controlId"/> is active, in one transaction. A repeat keeps the
    /// first instant. The check and the mark are one write against the lift: a lift that commits first leaves the
    /// workflow as it is, and a lift that commits after the check takes effect after the mark. A store can make a
    /// lift in flight wait for the check, or order the check first.
    /// <para>
    /// A workflow that is already marked, by any earlier mark, reads as <see cref="ControlCancelResult.Cancelled"/>
    /// whatever the control's state, and the call changes nothing. The caller cancels the workflow's live jobs after
    /// each <see cref="ControlCancelResult.Cancelled"/>, so when an attempt marks the workflow and fails before those
    /// cancels, its retry ends them, also after the lift. After the check finds the control ended, a store can read
    /// the mark with no lock: the lift waited for, or was ordered after, every mark of this control that passed the
    /// check. A read after the check sees each of those marks when it sees every commit made before the check
    /// returned. A statement-level read committed read does, as under Postgres, SQL Server, or Oracle READ COMMITTED.
    /// So does a locking read, and a read in a transaction that holds the database's write lock from its start, as
    /// under SQLite BEGIN IMMEDIATE. A snapshot fixed before the check read the control can miss a mark, and the call
    /// then returns <see cref="ControlCancelResult.ControlEnded"/> for a marked workflow. A transaction snapshot under
    /// SQL Server SNAPSHOT, Postgres REPEATABLE READ or SERIALIZABLE, or Oracle SERIALIZABLE is such a snapshot when
    /// an earlier statement in the transaction took it. A read before the check, outside one
    /// atomic step with it, can miss a mark that commits in between. The call that made that mark returns
    /// <see cref="ControlCancelResult.Cancelled"/> and its caller cancels the workflow's live jobs, but a caller that
    /// stops before those cancels and does not retry leaves them to run, so read the mark after the check.
    /// </para>
    /// </summary>
    /// <param name="controlId">The control the cancel serves.</param>
    /// <param name="workflowId">The workflow to mark.</param>
    /// <param name="now">The current instant, recorded as the cancel instant.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="ControlCancelResult.Cancelled"/> when the workflow is marked after the call: by this call while the
    /// control is active, or by an earlier mark whatever the control's state;
    /// <see cref="ControlCancelResult.NotCancellable"/> when the control is active and no workflow has the id; or
    /// <see cref="ControlCancelResult.ControlEnded"/> when the control is lifted or has no row and the workflow is not
    /// marked. Only the first mark of a workflow changes anything.
    /// </returns>
    ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
        Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels job <paramref name="jobId"/>, as <see cref="IJobStore.CancelJobAsync"/> does, with the audit record
    /// naming <paramref name="actor"/>, but only while control <paramref name="controlId"/> is active, in one
    /// transaction. A Scheduled or AwaitingParent job ends Cancelled at once, and a leased job is asked to stop. The
    /// check and the cancel are one write against the lift: a lift that commits first leaves the job as it is, and a
    /// lift that commits after the check takes effect after the cancel. A store can make a lift in flight wait for the
    /// check, or order the check first.
    /// </summary>
    /// <param name="controlId">The control the cancel serves.</param>
    /// <param name="jobId">The job to cancel.</param>
    /// <param name="actor">Who cancels it; recorded in the audit log.</param>
    /// <param name="now">The current instant, used for the transition and audit timestamps.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="ControlCancelResult.Cancelled"/> when the job is now Cancelled or asked to stop;
    /// <see cref="ControlCancelResult.NotCancellable"/> when the job is absent or terminal; or
    /// <see cref="ControlCancelResult.ControlEnded"/> when the control is lifted or has no row. Only
    /// <see cref="ControlCancelResult.Cancelled"/> writes anything.
    /// </returns>
    ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Reads the epoch and every active control in one consistent read.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The epoch and the rows that were active at it, in no particular order.</returns>
    ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the epoch alone: 0 before the first apply, then one more for every apply and lift.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The current epoch.</returns>
    ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads one control, active or lifted.</summary>
    /// <param name="controlId">The control to read.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The row, or null when no row has this id.</returns>
    ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the orphaned run-level and execution-level rows, active or lifted. A run-level row is an orphan
    /// when its run has no <see cref="RunAttribute.RunKey"/> index row left. An execution-level row is an orphan
    /// when no job has its execution id and either it names no <see cref="ControlRow.RunId"/> or that run has no
    /// <see cref="RunAttribute.RunKey"/> index row left. A run is found by its index row, never by a workflow id.
    /// <para>
    /// An execution-level row that names a run outlives its job while the run is indexed, because a run can name
    /// an execution before it creates the execution's job, and a control applied to such an id must still match
    /// the job the run creates later. Rows at any other scope are kept, and so is a row whose audit hold is still
    /// open, so its lift still finds it and releases the hold. It does not move the epoch: a deleted row matched
    /// nothing that still runs.
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default);
}

/// <summary>The five control verbs, from the most restrictive mode to the one that never changes the mode.</summary>
public enum ControlVerb
{
    /// <summary>Ends what it matches and refuses new starts.</summary>
    Cancel,

    /// <summary>Freezes what it matches until a release.</summary>
    Quarantine,

    /// <summary>Pauses what it matches and refuses new starts, until it is lifted.</summary>
    Disable,

    /// <summary>Refuses new starts and lets what runs finish.</summary>
    Drain,

    /// <summary>Takes away a capability from what it matches. It never pauses or ends anything.</summary>
    Revoke,
}

/// <summary>How a control names its scope.</summary>
public enum ControlScopeKind
{
    /// <summary>A fixed level: the key is <c>execution</c>, <c>run</c>, <c>deployment</c>, <c>definition</c>, <c>capability</c>, or <c>global</c>.</summary>
    Level,

    /// <summary>An app-defined scope attribute: the key and value of one attribute pair.</summary>
    Attribute,
}

/// <summary>A control to apply.</summary>
public sealed record NewControl
{
    /// <summary>The control's id, chosen by the caller.</summary>
    public required Guid ControlId { get; init; }

    /// <summary>Whether the scope is a fixed level or an attribute pair.</summary>
    public required ControlScopeKind ScopeKind { get; init; }

    /// <summary>The level name, or the attribute key.</summary>
    public required string ScopeKey { get; init; }

    /// <summary>What the level or attribute must equal to match, for example a run id or <c>tenant</c>'s value.</summary>
    public required string ScopeValue { get; init; }

    /// <summary>The verb.</summary>
    public required ControlVerb Verb { get; init; }

    /// <summary>For a revoke, the capability it takes away, or null for every capability. Null for other verbs.</summary>
    public string? Capability { get; init; }

    /// <summary>Who applies it.</summary>
    public required string Actor { get; init; }

    /// <summary>Why.</summary>
    public required string Reason { get; init; }

    /// <summary>
    /// The governance records the control holds from the purge until its lift, or null. A quarantine sets it.
    /// </summary>
    public GovernanceHoldScope? AuditHold { get; init; }

    /// <summary>
    /// For an execution-level control, the run the execution belongs to, or null. The control's
    /// <see cref="GovernanceRecordKind.ControlChange"/> records name it, so a reader of the run's records sees them.
    /// <see cref="IAgentControlStore.DeleteOrphanedControlsAsync"/> keeps the row while this run is indexed, even
    /// when no job has the execution id yet. A store rejects it on a control at any other scope.
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>
    /// For an execution-level control on a slot that starts or waits on a child run, that child run, or null. The
    /// control applies to the child run and every run below it. A store rejects it on a control at any other scope.
    /// </summary>
    public Guid? ChildRunId { get; init; }
}

/// <summary>A control as stored.</summary>
public sealed record ControlRow
{
    /// <summary>The control's id.</summary>
    public required Guid ControlId { get; init; }

    /// <summary>Whether the scope is a fixed level or an attribute pair.</summary>
    public required ControlScopeKind ScopeKind { get; init; }

    /// <summary>The level name, or the attribute key.</summary>
    public required string ScopeKey { get; init; }

    /// <summary>What the level or attribute must equal to match.</summary>
    public required string ScopeValue { get; init; }

    /// <summary>The verb.</summary>
    public required ControlVerb Verb { get; init; }

    /// <summary>For a revoke, the capability it takes away, or null for every capability.</summary>
    public string? Capability { get; init; }

    /// <summary>Who applied it.</summary>
    public required string Actor { get; init; }

    /// <summary>Why.</summary>
    public required string Reason { get; init; }

    /// <summary>When it was applied.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The epoch its apply moved to.</summary>
    public required long Epoch { get; init; }

    /// <summary>When it was lifted, or null while it is active.</summary>
    public DateTimeOffset? LiftedAt { get; init; }

    /// <summary>Who lifted it, or null while it is active.</summary>
    public string? LiftedBy { get; init; }

    /// <summary>The governance records the control holds until its lift, or null.</summary>
    public GovernanceHoldScope? AuditHold { get; init; }

    /// <summary>
    /// For an execution-level control, the run the execution belongs to, or null. While this run is indexed,
    /// <see cref="IAgentControlStore.DeleteOrphanedControlsAsync"/> keeps the row even when no job has the
    /// execution id.
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>For an execution-level control on a slot that starts or waits on a child run, that child run, or null.</summary>
    public Guid? ChildRunId { get; init; }
}

/// <summary>The control epoch and the controls that were active at it.</summary>
/// <param name="Epoch">The epoch.</param>
/// <param name="Active">The active rows.</param>
public sealed record ControlSet(long Epoch, IReadOnlyList<ControlRow> Active);

/// <summary>What <see cref="IAgentControlStore.ApplyControlAsync"/> did.</summary>
public enum ControlApplyResult
{
    /// <summary>The row was written, the epoch moved, and the job was enqueued.</summary>
    Applied,

    /// <summary>A row with this id and the same content exists. Nothing changed.</summary>
    AlreadyPresent,

    /// <summary>A row with this id and other content exists. Nothing changed.</summary>
    Conflict,
}

/// <summary>What <see cref="IAgentControlStore.LiftControlAsync"/> did.</summary>
public enum ControlLiftResult
{
    /// <summary>The control was active and is now lifted, the epoch moved, and the job was enqueued.</summary>
    Lifted,

    /// <summary>The control was already lifted. Nothing changed.</summary>
    AlreadyLifted,

    /// <summary>No control has this id. Nothing changed.</summary>
    NotFound,
}

/// <summary>What <see cref="IAgentControlStore.WakeWhileActiveAsync"/> did.</summary>
public enum ControlWakeResult
{
    /// <summary>The control was active, and the job is now due.</summary>
    Woken,

    /// <summary>The control was active, but the job is absent, leased, or terminal. Nothing changed.</summary>
    NotWaiting,

    /// <summary>The control is lifted or has no row. Nothing changed.</summary>
    ControlEnded,
}

/// <summary>
/// What <see cref="IAgentControlStore.MarkWorkflowCancelledWhileActiveAsync"/> or
/// <see cref="IAgentControlStore.CancelJobWhileActiveAsync"/> did.
/// </summary>
public enum ControlCancelResult
{
    /// <summary>
    /// The workflow is marked, by this call while the control was active or by an earlier mark; or the control was
    /// active, and the job is now Cancelled or asked to stop.
    /// </summary>
    Cancelled,

    /// <summary>The control was active, but the workflow is absent, or the job is absent or terminal. Nothing changed.</summary>
    NotCancellable,

    /// <summary>
    /// The control is lifted or has no row. Nothing changed. A mark returns this only for a workflow that is not
    /// marked; a workflow marked earlier reads as <see cref="Cancelled"/>.
    /// </summary>
    ControlEnded,
}

/// <summary>The governance record of a control change, as every store with <see cref="IAgentControlStore"/> writes it.</summary>
public static class ControlChangeRecords
{
    /// <summary>
    /// The <see cref="GovernanceRecordKind.ControlChange"/> record of <paramref name="row"/>'s apply, when
    /// <paramref name="liftedBy"/> is null, or of its lift by <paramref name="liftedBy"/>. The epoch is the one the
    /// change moved to. A run scope names the run, and an execution scope names the execution and the row's
    /// <see cref="ControlRow.RunId"/>; the reason goes in the detail.
    /// </summary>
    /// <param name="row">The control as the change leaves it, with the epoch its apply moved to.</param>
    /// <param name="epoch">The epoch the change moved to.</param>
    /// <param name="liftedBy">Who lifted it, or null for the apply.</param>
    /// <returns>The record.</returns>
    public static GovernanceRecord Of(ControlRow row, long epoch, string? liftedBy = null)
    {
        Guid? scoped = row.ScopeKind == ControlScopeKind.Level && Guid.TryParse(row.ScopeValue, out var id) ? id : null;
        return new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(row.ControlId, GovernanceRecordKind.ControlChange, liftedBy is null ? 0 : 1),
            Kind = GovernanceRecordKind.ControlChange,
            RunId = row.ScopeKey == "run" ? scoped : row.RunId,
            ExecutionId = row.ScopeKey == "execution" ? scoped : null,
            RelatedId = row.ControlId,
            ActorKind = GovernanceActorKind.Operator,
            Actor = liftedBy ?? row.Actor,
            Capability = row.Capability,
            Resource = row.ScopeKind == ControlScopeKind.Attribute ? $"{row.ScopeKey}={row.ScopeValue}" : $"{row.ScopeKey} {row.ScopeValue}",
            Outcome = liftedBy is null ? "Applied" : "Lifted",
            ReasonCode = row.Verb.ToString(),
            ControlEpoch = epoch,
            Detail = liftedBy is null ? Encoding.UTF8.GetBytes(row.Reason) : null,
        };
    }
}
