using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IGovernanceAuditStore</c>, like
/// <see cref="IAgentControlStore"/>) that keeps the insert-only governance audit trail of BackWave Agents.
/// <para>
/// A record is written once and never changed: there is no update op. Each record has a caller-chosen
/// <see cref="GovernanceRecord.RecordId"/>, derived from what it records, so every write is idempotent, and a
/// store-assigned <see cref="GovernanceRecordRow.Sequence"/> that orders the trail. Records do not belong to a
/// workflow: deleting a workflow never deletes one. Only <see cref="PurgeGovernanceRecordsAsync"/> deletes
/// them, and it skips every record a hold keeps. A store that implements <see cref="IAgentControlStore"/> also
/// implements this interface, and writes a <see cref="GovernanceRecordKind.ControlChange"/> record with every
/// apply and lift.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IGovernanceAuditStore
{
    /// <summary>
    /// Writes a decision record only while the attempt that decided it is still live and the control epoch is
    /// still the one it was decided under. The attempt is live while the execution's job is leased, at the
    /// record's attempt, and its lease has not expired at <paramref name="now"/>. The checks and the insert are
    /// one step, so a control committed or a lease lost before the insert keeps it out. With a
    /// <paramref name="transaction"/>, the checks run again at its commit, which fails when one no longer holds.
    /// </summary>
    /// <param name="decision">
    /// The record. <see cref="GovernanceRecord.ExecutionId"/>, <see cref="GovernanceRecord.Attempt"/>, and
    /// <see cref="GovernanceRecord.ControlEpoch"/> must be set.
    /// </param>
    /// <param name="now">The instant the record is stamped with and the lease is checked at.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the record commits or rolls back with the caller's transaction, and the result
    /// is provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c>
    /// rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The first that applies, checked in this order: <see cref="GovernanceWriteResult.AttemptNotLive"/> when the
    /// attempt is not live; <see cref="GovernanceWriteResult.AlreadyRecorded"/> when a record with this id exists,
    /// whatever its content; <see cref="GovernanceWriteResult.EpochMoved"/> when the epoch moved;
    /// <see cref="GovernanceWriteResult.ApprovalUsed"/> when the decision names an approval that a decision of
    /// another action already names; else <see cref="GovernanceWriteResult.Recorded"/>. The attempt comes first,
    /// so an attempt that lost its lease never reads its own earlier record as leave to go on. Only
    /// <see cref="GovernanceWriteResult.Recorded"/> writes anything.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// A required field is missing, the record breaks a bound (see <see cref="AppendGovernanceRecordsAsync"/>), or
    /// <paramref name="transaction"/> is not a transaction of this store. Nothing is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<GovernanceWriteResult> RecordDecisionAsync(
        GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="records"/> in order, all in one transaction. A record whose id exists, or appears
    /// earlier in the list, is not written again. A record that is written adds its
    /// <see cref="GovernanceRecord.RunAttributes"/> to its run's audit attributes; a repeat adds none.
    /// </summary>
    /// <param name="records">The records.</param>
    /// <param name="now">The instant every new record is stamped with.</param>
    /// <param name="transaction">Optional, as in <see cref="RecordDecisionAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// One result per record, in order: <see cref="GovernanceWriteResult.Recorded"/> or
    /// <see cref="GovernanceWriteResult.AlreadyRecorded"/>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// A record's <see cref="GovernanceRecord.Detail"/> is larger than <see cref="StoreBounds.MaxGovernanceDetailBytes"/>,
    /// one of its text fields is longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>, it has run
    /// attributes but no run, or <paramref name="transaction"/> is not a transaction of this store. Nothing of the
    /// list is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
        IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of the records that match <paramref name="query"/>, in ascending
    /// <see cref="GovernanceRecordRow.Sequence"/> after <see cref="GovernanceRecordQuery.After"/>. Paging from 0
    /// with the last sequence of each page returns every matching record once.
    /// </summary>
    /// <param name="query">The filter and the page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Up to <see cref="GovernanceRecordQuery.Limit"/> records; empty past the last.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The limit is less than 1.</exception>
    ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        GovernanceRecordQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of the open dispatches: the <see cref="GovernanceRecordKind.EffectDecision"/> records with
    /// <see cref="GovernanceDecision.Allow"/> that no <see cref="GovernanceRecordKind.Outcome"/> or
    /// <see cref="GovernanceRecordKind.OutcomeUnknown"/> record names in its <see cref="GovernanceRecord.RelatedId"/>,
    /// in ascending sequence.
    /// </summary>
    /// <param name="executionId">Only the decisions of this execution, or null for every execution.</param>
    /// <param name="after">The last sequence of the previous page, or 0.</param>
    /// <param name="limit">The largest page, at least 1, clamped to <see cref="StoreBounds.MaxMonitorPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Up to <paramref name="limit"/> decisions; empty past the last.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
        Guid? executionId, long after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Places a hold that keeps, from the purge, every record its <see cref="GovernanceHold.Scope"/> names, every
    /// record whose <see cref="GovernanceRecord.RelatedId"/> is the hold's id, and every record whose
    /// <see cref="GovernanceRecord.RelatedId"/> is the id of a record it keeps, to a fixed point, until one full
    /// retention window after its release.
    /// </summary>
    /// <param name="hold">The hold. Its id is the caller's, so a retry places nothing new.</param>
    /// <param name="now">The instant the hold records as its placement.</param>
    /// <param name="transaction">Optional, as in <see cref="RecordDecisionAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="GovernanceHoldPlaceResult.Placed"/>; <see cref="GovernanceHoldPlaceResult.AlreadyPresent"/> when a
    /// hold with this id and the same content exists; <see cref="GovernanceHoldPlaceResult.Conflict"/> when it has
    /// other content.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The actor is empty or longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>, a capability scope's name
    /// is longer than it, the reason is more UTF-8 bytes than <see cref="StoreBounds.MaxGovernanceDetailBytes"/>, the
    /// scope is not a kind <see cref="GovernanceHoldScope"/> defines, or <paramref name="transaction"/> is not a
    /// transaction of this store. Nothing is placed.
    /// </exception>
    ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
        GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Releases an open hold. Its records stay kept until one full retention window after <paramref name="now"/>.</summary>
    /// <param name="holdId">The hold.</param>
    /// <param name="actor">Who releases it.</param>
    /// <param name="now">The instant the hold records as its release.</param>
    /// <param name="transaction">Optional, as in <see cref="RecordDecisionAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="GovernanceHoldReleaseResult.Released"/>, or <see cref="GovernanceHoldReleaseResult.AlreadyReleased"/>
    /// or <see cref="GovernanceHoldReleaseResult.NotFound"/>, which change nothing.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="actor"/> is empty or longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>. Nothing changes.
    /// </exception>
    ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
        Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Reads one hold, open or released.</summary>
    /// <param name="holdId">The hold.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The hold, or null when no hold has this id.</returns>
    ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes up to <paramref name="maxRecords"/> records stamped before <paramref name="cutoff"/>, skipping
    /// every record a hold keeps, and every record related to a kept record (see
    /// <see cref="PlaceGovernanceHoldAsync"/>): a hold keeps while it is open, or released at or after
    /// <paramref name="cutoff"/>. With
    /// <paramref name="cutoff"/> = now minus the retention window, a released hold keeps its records one full
    /// window after its release. It also keeps every <see cref="GovernanceRecordKind.EffectDecision"/> and
    /// <see cref="GovernanceRecordKind.SignalDecision"/> record of an open run, and every record related to it, so a
    /// later attempt still finds each earlier decision. A run is open while one of its members is not
    /// <see cref="JobState.Succeeded"/> or <see cref="JobState.Cancelled"/>, so a dead-lettered or quarantined member
    /// keeps it open. Its members are those of the workflows its <see cref="RunAttribute.RunKey"/> index rows name, or,
    /// when it has none, the decision's execution and that job's workflow. It never deletes a record above the
    /// lowest cursor of a registered exporter, so every exporter gets every record. A run's audit attributes are
    /// deleted with its last record.
    /// </summary>
    /// <param name="cutoff">Records stamped before this instant may be deleted.</param>
    /// <param name="maxRecords">The most records to delete, at least 1, clamped to <see cref="StoreBounds.MaxPurgeBatch"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many records were deleted. Fewer than the clamped <paramref name="maxRecords"/> means none is left to delete.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRecords"/> is less than 1.</exception>
    ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims the next records of an exporter under a lease, in ascending sequence after its cursor. Only one
    /// worker holds an exporter's lease at a time; the worker that holds it may claim again, which renews it.
    /// The first claim of an exporter registers it with a cursor of 0, and from then on the purge never deletes
    /// a record above its cursor. The claim reads only records at or below the audit commit horizon: a
    /// sequence at or below which every record write has committed or rolled back. So the cursor never passes
    /// a record whose transaction is still open, even though its sequence is lower than one that committed.
    /// A claim moves nothing: the cursor moves only with <see cref="ReportGovernanceExportAsync"/>, so a batch
    /// that is never reported is claimed again.
    /// </summary>
    /// <param name="request">The exporter, the worker, the batch, the lease, and the instant.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The claim: acquired with up to <see cref="GovernanceExportClaimRequest.MaxRecords"/> records, or not
    /// acquired with none while another worker's lease is live at <see cref="GovernanceExportClaimRequest.Now"/>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The exporter id is empty or longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>, or the worker id is empty.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The batch is less than 1, or the lease is not positive.</exception>
    ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(
        GovernanceExportClaimRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves an exporter's cursor to <paramref name="exportedThrough"/>, the last sequence of a claimed batch
    /// that the sink now holds, fenced by the claim's lease. A cursor never moves back, so a repeat is applied
    /// and changes nothing.
    /// </summary>
    /// <param name="exporterId">The exporter.</param>
    /// <param name="workerId">The worker that claimed the batch.</param>
    /// <param name="exportedThrough">The last sequence of the batch.</param>
    /// <param name="now">The instant the lease is checked at.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="GovernanceExportReportResult.Applied"/>; <see cref="GovernanceExportReportResult.FenceRejected"/>
    /// when <paramref name="workerId"/> does not hold a lease that is live at <paramref name="now"/>; or
    /// <see cref="GovernanceExportReportResult.UnknownExporter"/>. A refusal changes nothing.
    /// </returns>
    ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
        string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Reads every registered exporter with its cursor and lease, by exporter id.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The exporters, ordered by id, ordinally.</returns>
    ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an exporter and its cursor, so it no longer keeps records from the purge. A worker that claims
    /// it again registers it again with a cursor of 0.
    /// </summary>
    /// <param name="exporterId">The exporter.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>True when it was registered; false when no exporter has this id.</returns>
    ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default);
}

/// <summary>A claim of <see cref="IGovernanceAuditStore.ClaimGovernanceExportAsync"/>.</summary>
/// <param name="ExporterId">The exporter, at most <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</param>
/// <param name="WorkerId">The worker that claims and later reports.</param>
/// <param name="MaxRecords">The largest batch, at least 1, clamped to <see cref="StoreBounds.MaxMonitorPageSize"/>.</param>
/// <param name="Lease">How long the claim holds the exporter. It must cover the export of the batch.</param>
/// <param name="Now">The instant the lease starts and the current lease is checked at.</param>
public sealed record GovernanceExportClaimRequest(string ExporterId, string WorkerId, int MaxRecords, TimeSpan Lease, DateTimeOffset Now);

/// <summary>What <see cref="IGovernanceAuditStore.ClaimGovernanceExportAsync"/> claimed.</summary>
/// <param name="Acquired">Whether the worker holds the exporter's lease.</param>
/// <param name="Cursor">The exporter's cursor: every record at or below it was exported.</param>
/// <param name="Records">The records to export, in ascending sequence; empty when not acquired or none is due.</param>
public sealed record GovernanceExportClaim(bool Acquired, long Cursor, IReadOnlyList<GovernanceRecordRow> Records);

/// <summary>What <see cref="IGovernanceAuditStore.ReportGovernanceExportAsync"/> did.</summary>
public enum GovernanceExportReportResult
{
    /// <summary>The cursor is at the reported sequence or past it.</summary>
    Applied,

    /// <summary>The worker does not hold a live lease on the exporter. Nothing changed; the batch is claimed again.</summary>
    FenceRejected,

    /// <summary>No exporter has this id. Nothing changed.</summary>
    UnknownExporter,
}

/// <summary>A registered exporter.</summary>
/// <param name="ExporterId">The exporter.</param>
/// <param name="Cursor">Every record at or below this sequence was exported. The purge never deletes a record above it.</param>
/// <param name="LeaseOwner">The worker that last acquired it.</param>
/// <param name="LeaseExpiry">When that worker's lease ends.</param>
public sealed record GovernanceExporterRow(string ExporterId, long Cursor, string LeaseOwner, DateTimeOffset LeaseExpiry);

/// <summary>What a governance record records.</summary>
public enum GovernanceRecordKind
{
    /// <summary>A run started.</summary>
    RunStarted,

    /// <summary>A governed effect was decided: allowed, denied, sent for approval, or held.</summary>
    EffectDecision,

    /// <summary>A dispatched effect returned.</summary>
    Outcome,

    /// <summary>A dispatched effect's attempt ended before it recorded the outcome.</summary>
    OutcomeUnknown,

    /// <summary>A signal's sender was checked when a run took it.</summary>
    SignalDecision,

    /// <summary>A control was applied or lifted.</summary>
    ControlChange,

    /// <summary>A budget was reserved, settled, or exceeded.</summary>
    BudgetEvent,

    /// <summary>A rerun of a node was asked for.</summary>
    RerunRequested,

    /// <summary>A rerun of a node ran or no-opped.</summary>
    RerunResolved,

    /// <summary>The app reported a grant change.</summary>
    GrantChange,
}

/// <summary>Who did what a governance record records.</summary>
public enum GovernanceActorKind
{
    /// <summary>An operator, through the operator API.</summary>
    Operator,

    /// <summary>An agent run.</summary>
    Agent,

    /// <summary>The app, through the client API.</summary>
    Application,

    /// <summary>BackWave itself, for example a sweep.</summary>
    System,
}

/// <summary>What a governed effect's policy decided.</summary>
public enum GovernanceDecision
{
    /// <summary>The effect may be dispatched.</summary>
    Allow,

    /// <summary>The effect is refused.</summary>
    Deny,

    /// <summary>The effect waits for an approval.</summary>
    RequireApproval,

    /// <summary>The effect waits for a control to be lifted.</summary>
    Held,
}

/// <summary>What a governance record write did.</summary>
public enum GovernanceWriteResult
{
    /// <summary>The record was written.</summary>
    Recorded,

    /// <summary>A record with this id exists. Nothing changed.</summary>
    AlreadyRecorded,

    /// <summary>The control epoch moved since the decision. Nothing changed; decide again.</summary>
    EpochMoved,

    /// <summary>The deciding attempt is not leased, is not the job's current attempt, or its lease expired. Nothing changed.</summary>
    AttemptNotLive,

    /// <summary>A decision of another action already names the decision's approval. Nothing changed; an approval allows one action.</summary>
    ApprovalUsed,
}

/// <summary>What <see cref="IGovernanceAuditStore.PlaceGovernanceHoldAsync"/> did.</summary>
public enum GovernanceHoldPlaceResult
{
    /// <summary>The hold was placed.</summary>
    Placed,

    /// <summary>A hold with this id and the same content exists. Nothing changed.</summary>
    AlreadyPresent,

    /// <summary>A hold with this id and other content exists. Nothing changed.</summary>
    Conflict,
}

/// <summary>What <see cref="IGovernanceAuditStore.ReleaseGovernanceHoldAsync"/> did.</summary>
public enum GovernanceHoldReleaseResult
{
    /// <summary>The hold was open and is now released.</summary>
    Released,

    /// <summary>The hold was already released. Nothing changed.</summary>
    AlreadyReleased,

    /// <summary>No hold has this id. Nothing changed.</summary>
    NotFound,
}

/// <summary>
/// One governance audit record, as written. Ids, codes, the actor, the approver, the subject, and the resource are stored as
/// plain text; parameters, policy traces, and free-text reasons go in <see cref="Detail"/>.
/// </summary>
public sealed record GovernanceRecord
{
    /// <summary>
    /// The record's id, derived from what it records with <see cref="GovernanceRecordIds.Derive"/>, so every
    /// write of the same fact has the same id.
    /// </summary>
    public required Guid RecordId { get; init; }

    /// <summary>What it records.</summary>
    public required GovernanceRecordKind Kind { get; init; }

    /// <summary>The run, or null for a record that names no run.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The run's segment: the workflow the record was made in.</summary>
    public Guid? SegmentId { get; init; }

    /// <summary>The node execution: the slot job, the same across its attempts.</summary>
    public Guid? ExecutionId { get; init; }

    /// <summary>The execution's attempt.</summary>
    public int? Attempt { get; init; }

    /// <summary>The action: the slot that proposed the effect, and the effect's idempotency key.</summary>
    public Guid? ActionId { get; init; }

    /// <summary>
    /// The record or row this one is about: for an outcome, the decision record; for a control change, the
    /// control. An <see cref="GovernanceRecordKind.Outcome"/> or <see cref="GovernanceRecordKind.OutcomeUnknown"/>
    /// copies <see cref="RunId"/>, <see cref="ActionId"/>, and <see cref="Capability"/> from its decision.
    /// </summary>
    public Guid? RelatedId { get; init; }

    /// <summary>What kind of actor did it.</summary>
    public GovernanceActorKind? ActorKind { get; init; }

    /// <summary>Who did it.</summary>
    public string? Actor { get; init; }

    /// <summary>What the run is about.</summary>
    public string? Subject { get; init; }

    /// <summary>The agent identity the run acts as.</summary>
    public string? Agent { get; init; }

    /// <summary>The agent definition version.</summary>
    public int? DefinitionVersion { get; init; }

    /// <summary>The deployment.</summary>
    public string? Deployment { get; init; }

    /// <summary>The capability concerned.</summary>
    public string? Capability { get; init; }

    /// <summary>The effect's name.</summary>
    public string? Effect { get; init; }

    /// <summary>What the effect or control acts on.</summary>
    public string? Resource { get; init; }

    /// <summary>What the policy decided.</summary>
    public GovernanceDecision? Decision { get; init; }

    /// <summary>How it ended.</summary>
    public string? Outcome { get; init; }

    /// <summary>A short machine-readable reason.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>The hash of the effect's canonical parameters.</summary>
    public string? ActionHash { get; init; }

    /// <summary>
    /// For a decision that weighed a person's answer to an approval, who answered: the approver of the approval
    /// that allowed it, of the rejection that denied it, or of the approval that it turned away or that did not
    /// match it. Null for every other record, also for a decision that another check made while an answer was in
    /// hand. It names the approver in plain text, so a reader of the trail sees who approved or rejected an action
    /// without the protected <see cref="Detail"/>. It is the name the approver answered with, which an approver
    /// check vetted only when the app set one.
    /// </summary>
    public string? Approver { get; init; }

    /// <summary>
    /// For a decision that an approval allowed, the approval it used. Every decision that names one approval is a
    /// decision of one action.
    /// </summary>
    public Guid? ApprovalId { get; init; }

    /// <summary>
    /// The control epoch: for a decision, the epoch it was decided under; for a control change, the epoch the
    /// change moved to.
    /// </summary>
    public long? ControlEpoch { get; init; }

    /// <summary>The protected detail, at most <see cref="StoreBounds.MaxGovernanceDetailBytes"/> bytes.</summary>
    public byte[]? Detail { get; init; }

    /// <summary>
    /// On a write, index rows of <see cref="RunId"/>'s run to add to its audit attributes, which outlive the
    /// run's own index. On a read, the run's audit attributes. They let a hold and a filtered read find the
    /// run's records.
    /// </summary>
    public IReadOnlyCollection<RunAttribute> RunAttributes { get; init; } = [];
}

/// <summary>A governance record as stored.</summary>
/// <param name="Sequence">The record's position in the trail, assigned by the store, ascending in insert order.</param>
/// <param name="RecordedAt">When it was written.</param>
/// <param name="Record">The record.</param>
public sealed record GovernanceRecordRow(long Sequence, DateTimeOffset RecordedAt, GovernanceRecord Record);

/// <summary>A filter and a page of <see cref="IGovernanceAuditStore.ListGovernanceRecordsAsync"/>.</summary>
public sealed record GovernanceRecordQuery
{
    /// <summary>The last sequence of the previous page, or 0 for the first page.</summary>
    public long After { get; init; }

    /// <summary>The largest page, at least 1, clamped to <see cref="StoreBounds.MaxMonitorPageSize"/>. Defaults to 100.</summary>
    public int Limit { get; init; } = 100;

    /// <summary>Only the record with this id, or null. With it, a page holds the record or nothing.</summary>
    public Guid? RecordId { get; init; }

    /// <summary>Only the records of this run, or null.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Only the records of this execution, or null.</summary>
    public Guid? ExecutionId { get; init; }

    /// <summary>
    /// Only the records of this action, or null: every decision on it, in every execution and attempt, and
    /// every outcome of those decisions.
    /// </summary>
    public Guid? ActionId { get; init; }

    /// <summary>Only the records of this kind, or null.</summary>
    public GovernanceRecordKind? Kind { get; init; }

    /// <summary>
    /// Only the records of runs whose audit attributes hold every one of these rows, matched ordinally. A
    /// record with no run matches only an empty set.
    /// </summary>
    public IReadOnlyCollection<RunAttribute> Attributes { get; init; } = [];
}

/// <summary>A hold to place.</summary>
public sealed record GovernanceHold
{
    /// <summary>The hold's id, chosen by the caller.</summary>
    public required Guid HoldId { get; init; }

    /// <summary>The records it keeps.</summary>
    public required GovernanceHoldScope Scope { get; init; }

    /// <summary>Who places it. At most <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public required string Actor { get; init; }

    /// <summary>Why. At most <see cref="StoreBounds.MaxGovernanceDetailBytes"/> bytes in UTF-8.</summary>
    public required string Reason { get; init; }
}

/// <summary>
/// The records a hold keeps: those of the runs with one audit attribute, or those of one capability. These are the
/// only kinds; no other assembly can add one.
/// </summary>
public abstract record GovernanceHoldScope
{
    private GovernanceHoldScope()
    {
    }

    /// <summary>Whether the scope names <paramref name="record"/>, whose run has <paramref name="runAttributes"/>.</summary>
    internal abstract bool Names(GovernanceRecord record, IReadOnlySet<RunAttribute> runAttributes);

    /// <summary>Every record of a run whose audit attributes hold <paramref name="Attribute"/>.</summary>
    /// <param name="Attribute">The audit attribute.</param>
    /// <exception cref="ArgumentNullException"><paramref name="Attribute"/> is null.</exception>
    public sealed record Runs(RunAttribute Attribute) : GovernanceHoldScope
    {
        /// <summary>The audit attribute.</summary>
        public RunAttribute Attribute { get; init => field = Require(value); } = Require(Attribute);

        internal override bool Names(GovernanceRecord record, IReadOnlySet<RunAttribute> runAttributes) => runAttributes.Contains(Attribute);

        private static RunAttribute Require(RunAttribute attribute)
            => attribute ?? throw new ArgumentNullException(nameof(Attribute), "A runs hold names its audit attribute.");
    }

    /// <summary>Every record whose <see cref="GovernanceRecord.Capability"/> is <paramref name="Name"/>, compared ordinally.</summary>
    /// <param name="Name">The capability.</param>
    /// <exception cref="ArgumentException"><paramref name="Name"/> is null or empty.</exception>
    public sealed record Capability(string Name) : GovernanceHoldScope
    {
        /// <summary>The capability.</summary>
        public string Name { get; init => field = Require(value); } = Require(Name);

        internal override bool Names(GovernanceRecord record, IReadOnlySet<RunAttribute> runAttributes)
            => string.Equals(record.Capability, Name, StringComparison.Ordinal);

        private static string Require(string name)
            => string.IsNullOrEmpty(name) ? throw new ArgumentException("A capability hold names its capability.", nameof(Name)) : name;
    }
}

/// <summary>A hold as stored.</summary>
/// <param name="Hold">The hold.</param>
/// <param name="PlacedAt">When it was placed.</param>
/// <param name="ReleasedAt">When it was released, or null while it is open.</param>
/// <param name="ReleasedBy">Who released it, or null while it is open.</param>
public sealed record GovernanceHoldRow(GovernanceHold Hold, DateTimeOffset PlacedAt, DateTimeOffset? ReleasedAt, string? ReleasedBy);

/// <summary>Derives a governance record's id from what it records.</summary>
public static class GovernanceRecordIds
{
    /// <summary>
    /// A version 8 UUID from SHA-256 over <paramref name="subject"/>, <paramref name="kind"/>, and
    /// <paramref name="attempt"/>. The same three always give the same id.
    /// </summary>
    /// <param name="subject">What the record is about: an execution, a run, or a control.</param>
    /// <param name="kind">The record's kind.</param>
    /// <param name="attempt">The execution's attempt, or another counter that tells apart the subject's records of one kind.</param>
    /// <returns>The record id.</returns>
    public static Guid Derive(Guid subject, GovernanceRecordKind kind, int attempt)
    {
        Span<byte> input = stackalloc byte[16 + 64];
        subject.TryWriteBytes(input, bigEndian: true, out _);
        var length = 16 + Encoding.UTF8.GetBytes($"audit:{kind}:{attempt}", input[16..]);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input[..length], hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }
}
