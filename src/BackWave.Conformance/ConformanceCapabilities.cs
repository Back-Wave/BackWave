using BackWave.Storage;

namespace BackWave.Conformance;

/// <summary>
/// The optional capabilities an adapter's certification class declares through
/// <see cref="ConformanceSuite.Capabilities"/>. Each flag names a hook or store feature the suite
/// cannot assume, and the clauses that need it are gated on the declaration: a declared capability
/// whose hook still returns its default fails those clauses, so a lapsed hook can never pass in
/// silence, and an undeclared capability makes them return early with a "skipped" line on the test
/// output. Declare exactly the set your subclass provides.
/// </summary>
[Flags]
public enum ConformanceCapabilities
{
    /// <summary>No optional capability; only the mandatory spine runs.</summary>
    None = 0,

    /// <summary>
    /// The store overrides <see cref="IJobStore.ClaimBatchAsync"/> to report a real
    /// <see cref="ClaimResult.NextDue"/>. Declaring it proves the next-due hint is exact; without it
    /// the next-due clauses certify only the documented <c>null</c> fallback.
    /// </summary>
    NextDue = 1 << 0,

    /// <summary>
    /// The store implements the optional hand-back <see cref="IJobStore.RelinquishLeasesAsync"/>.
    /// Declaring it proves a stopping worker returns its leases at once; without it the hand-back clauses
    /// certify only the interface default of relinquishing nothing.
    /// </summary>
    LeaseRelinquish = 1 << 1,

    /// <summary>
    /// The store applies a batched outcome report as one all-or-nothing unit. Declaring it proves an
    /// over-limit row aborts the whole batch instead of leaving earlier rows applied.
    /// </summary>
    AtomicBatchOutcomes = 1 << 2,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.CreateFaultArmedStoreAsync"/>. Declaring it proves
    /// every multi-effect operation lands all-or-nothing when interrupted before commit.
    /// </summary>
    FaultInjection = 1 << 3,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.CreateInterleavingStoreAsync"/>. Declaring it
    /// proves the read-then-write races the suite pins deterministically (a claim against a queue's first
    /// config write, two creates of one workflow) resolve without a raw database error.
    /// </summary>
    ForcedInterleaving = 1 << 4,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.HoldQueueConfigLockAsync"/>. Declaring it proves
    /// the per-queue lock the claim read path and the operator config setters share really serializes a
    /// claim against a queue's first-ever settings write.
    /// </summary>
    QueueConfigLock = 1 << 5,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.HoldTagRowAsync"/>. Declaring it proves a tag
    /// insert that meets a concurrently committed duplicate converges idempotently instead of surfacing a
    /// duplicate-key error.
    /// </summary>
    ConcurrentTagInsert = 1 << 6,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.HoldEdgeRowAsync"/>. Declaring it proves the same
    /// convergence for a workflow's structural-edge insert.
    /// </summary>
    ConcurrentEdgeInsert = 1 << 7,

    /// <summary>
    /// The subclass overrides <see cref="ConformanceSuite.TryStoreUndefinedJobStateAsync"/>. Declaring it
    /// proves a job state written out of band, outside <see cref="JobState"/>, is met with a named
    /// invariant violation instead of a raw cast.
    /// </summary>
    OutOfBandStateWrite = 1 << 8,

    /// <summary>
    /// The store overrides <see cref="IJobStore.TryReportObserverDeliveriesAsync"/> to name its
    /// refusals. Declaring it proves an unknown observer and a fenced-out worker are each reported as such;
    /// without it the clauses certify only that the refused write changed nothing.
    /// </summary>
    ObserverReportOutcomes = 1 << 9,

    /// <summary>
    /// The store overrides <see cref="IJobStore.WritePumpStatusesAsync"/> and
    /// <see cref="IJobStore.ListPumpStatusesAsync"/>. Declaring it proves a written Pump status reads back
    /// field for field, a second write replaces the first, and the reap deletes only rows written before its
    /// cutoff, never more than its cap; without it the clauses certify only that the defaults write and
    /// list nothing.
    /// </summary>
    PumpStatuses = 1 << 10,

    /// <summary>
    /// The store implements <see cref="IStateBlobStore"/>. Declaring it proves a state blob is stored once
    /// and never replaced, reads back byte for byte, respects <see cref="StoreBounds.MaxStateBlobBytes"/>,
    /// needs an existing workflow but no lease, and is deleted with its workflow's last member. A store
    /// that does not implement the interface leaves it undeclared, and the clauses are skipped.
    /// </summary>
    StateBlobs = 1 << 11,

    /// <summary>
    /// The store implements <see cref="IRunIndexStore"/>. Declaring it proves a run start writes its
    /// workflow, initial state blob, and index rows together or not at all, the lookup by key and value is
    /// exact and pages in order with no duplicate and no gap, the rows are deleted with the workflow's
    /// last member, and a start with a summary row on a store that keeps no run summaries throws a
    /// <see cref="NotSupportedException"/> and writes nothing. A store that does not implement the interface
    /// leaves it undeclared, and the clauses are skipped.
    /// </summary>
    RunIndex = 1 << 12,

    /// <summary>
    /// The store implements <see cref="ISignalInboxStore"/>. Declaring it proves a signal posted before its
    /// slot waits is claimed when the slot decides, a decision is keyed by the slot so a signal is claimed
    /// once, dedupe and the per-run cap hold, an ended run takes no signal, a post wakes the waiting slot even
    /// in a caller transaction, the deadline and expiry count right, a control hold is keyed by the slot, is
    /// never woken by a post, and is found by its control while its successor waits, and the rows are deleted
    /// with the workflow's last member. A store that does not implement the interface leaves it undeclared, and the
    /// clauses are skipped.
    /// </summary>
    SignalInbox = 1 << 13,

    /// <summary>
    /// The store implements <see cref="IAgentControlStore"/>. Declaring it proves every apply and lift moves the
    /// control epoch by one in the same transaction, an apply is keyed by its control id and enqueues its job
    /// with the row, a caller transaction commits or rolls back all of it, and control rows outlive their run
    /// until the cleanup deletes the orphans. A store that declares it also implements
    /// <see cref="IRunIndexStore"/>, which the cleanup finds runs by. A store that does not implement the
    /// interface leaves it undeclared, and the clauses are skipped.
    /// </summary>
    AgentControls = 1 << 14,

    /// <summary>
    /// The store implements <see cref="IGovernanceAuditStore"/>. Declaring it proves a record is written once per
    /// record id, a decision is written only under an unmoved control epoch by a live attempt, records outlive
    /// their run's workflow, the purge skips every record a hold keeps until one window after its release, the
    /// list pages in sequence order and filters exactly, open dispatches are the allows with no outcome, a
    /// control change is recorded with its epoch, and a faulted write and a rolled-back caller transaction leave
    /// nothing. A store that declares it also implements <see cref="IAgentControlStore"/> and
    /// <see cref="IRunIndexStore"/>. A store that does not implement the interface leaves it undeclared, and the
    /// clauses are skipped.
    /// </summary>
    GovernanceAudit = 1 << 15,

    /// <summary>
    /// The store makes every write wait while another transaction that wrote is open, as SQLite's
    /// <c>BEGIN IMMEDIATE</c> does. No record can then commit while an earlier one is open, so the audit export
    /// commit horizon clauses start the later write while the caller transaction is open, fail if it returns
    /// within 1 s, then end the caller transaction and say so. Without the declaration they write the later
    /// record while the caller transaction is open, and a store whose write waits for it, or throws because it
    /// cannot wait, fails them. A store that declares it must wait well past the 1 s probe before it gives up: 5 s,
    /// the SQLite adapter's default busy timeout, is safe, and 1 s to 2 s can fail the clauses at random.
    /// </summary>
    SerializedWriters = 1 << 16,

    /// <summary>
    /// The store implements <see cref="IBudgetStore"/>. Declaring it proves a reservation reserves on every
    /// budget it draws on or on none, that concurrent reservations never take a Hard budget past its limit,
    /// that a Hard budget denies a reservation with no bound, that a settle charges once, that the reclaim
    /// charges a dead attempt at its bound and a late settle corrects it, and that only run-scoped budgets
    /// and the reservations go with their workflow. A store that does not implement the interface leaves it
    /// undeclared, and the clauses are skipped.
    /// </summary>
    Budgets = 1 << 17,

    /// <summary>
    /// The store implements <see cref="IRunContinuationStore"/>. Declaring it proves a run continues in a new
    /// segment with its states, its output, its index rows, its signals in order, and its run-scoped budgets, all or
    /// nothing; that a cancelled segment does not continue and a segment continues once; that a signal posted, or a
    /// run-scoped budget set, on the old segment reaches the new one; and that a purge of the old segment keeps the
    /// run's budgets, its signal dedupe keys, and the decisions the run can still read. A store that declares it
    /// also implements <see cref="IRunIndexStore"/>, <see cref="IStateBlobStore"/>, <see cref="ISignalInboxStore"/>,
    /// and <see cref="IBudgetStore"/>. A store that does not implement the interface leaves it undeclared, and the
    /// clauses are skipped.
    /// </summary>
    RunContinuation = 1 << 18,

    /// <summary>
    /// The store implements <see cref="IJobHistoryBatchStore"/>. Declaring it proves each existing job's list
    /// equals its own <see cref="IJobStore.GetJobHistoryAsync"/> list, oldest first, once per job even when an id
    /// repeats; that a job with no recorded transition maps to an empty list while an unknown or purged id is
    /// absent; and that a batch of more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids is rejected. A store
    /// that does not implement the interface leaves it undeclared, and the clauses are skipped.
    /// </summary>
    JobHistoryBatch = 1 << 19,

    /// <summary>
    /// The store implements <see cref="IJobOutputBatchStore"/>. Declaring it proves the batch holds, for each job,
    /// exactly what <see cref="IJobStore.GetJobOutputAsync"/> returns for it: the same bytes for a job with output,
    /// an empty blob included, and no key for a job without output, one that did not succeed, an unknown one, or a
    /// purged one; that each key appears once even when an id repeats; and that a batch of more than
    /// <see cref="StoreBounds.MaxMonitorPageSize"/> ids is rejected. A store that does not implement the interface
    /// leaves it undeclared, and the clauses are skipped.
    /// </summary>
    JobOutputBatch = 1 << 20,

    /// <summary>
    /// The store implements <see cref="IAgentRunSummaryStore"/>. Declaring it proves that:
    /// <list type="bullet">
    /// <item><description>
    /// A run start writes its summary row dirty, with the start values and the start instant as its refresh time,
    /// together with the run or not at all, also in the caller's transaction. A start the store rejects, or whose
    /// summary names another run or is not valid, for example with a text that holds an unpaired UTF-16 surrogate,
    /// writes no row, and a start over a row left behind replaces it.
    /// </description></item>
    /// <item><description>
    /// A mark makes each row it names dirty once per call, for up to <see cref="StoreBounds.MaxMonitorPageSize"/>
    /// ids; a larger mark is rejected and marks nothing.
    /// </description></item>
    /// <item><description>
    /// A stale mark makes each clean row with no end time that it names stale at once, so a claim takes it after
    /// every dirty row and before every other stale row, and leaves every other row as it is, for up to
    /// <see cref="StoreBounds.MaxMonitorPageSize"/> ids; a larger stale mark is rejected and changes nothing.
    /// </description></item>
    /// <item><description>
    /// A write at the version it read stores every value as given, the longest text and a non-ASCII text with a
    /// surrogate pair included, and its refresh time, and cleans the row. A write after a later mark stores them too
    /// and leaves the row dirty. A stale write, a write above the dirty version, and a write for a run with no row are
    /// refused.
    /// </description></item>
    /// <item><description>
    /// A write of several runs decides each write on its own version and answers in the order of the writes, stores
    /// each accepted write's values, due time, and walk start on its own row, and checks every write before it writes
    /// any.
    /// It takes up to <see cref="StoreBounds.MaxMonitorPageSize"/> writes; a larger write is rejected and writes none.
    /// </description></item>
    /// <item><description>
    /// A claim returns the walk start of the row's last accepted write, also of a write that left the row dirty, and
    /// an accepted write with another walk start replaces it. A refused write, a stale mark, and a set-aside leave the
    /// walk start as it was, and a start over a row left behind clears it.
    /// </description></item>
    /// <item><description>
    /// A clean live row goes stale from the later of its last write's due time and that write's time, and a row
    /// whose last write gave no due time never goes stale; a mark still makes it dirty. A refused write leaves the
    /// instant as it was.
    /// </description></item>
    /// <item><description>
    /// A set-aside deletes the row of a run that no workflow indexes, and of any other row sets only the refresh time.
    /// </description></item>
    /// <item><description>
    /// A claim takes dirty rows before stale ones, the dirty rows oldest refresh first and the stale rows earliest
    /// stale instant first, within its agents, its refresh and stale instants, and its limit. It sets the refresh
    /// time of each row it returns and the stale instant of each stale row it returns, and changes nothing else.
    /// Claims made at once, or one after another within the refresh interval, take disjoint rows, and together they
    /// take every row that needs a refresh.
    /// </description></item>
    /// <item><description>
    /// A member read returns, in one call, every member of every workflow that holds the <c>$run</c> row of a run it
    /// names, as a job read returns it but with no tags and no output, with whether an edge ends at it and the output
    /// of a member that succeeded, each workflow's members in enqueue order. It reads each run once, reads nothing
    /// for an unknown run or an empty list, and rejects more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids.
    /// </description></item>
    /// <item><description>
    /// A read of members by job id returns each workflow member it names once, as a job read returns it but with no
    /// tags and no output, with the output of a member that succeeded. It reads nothing for a job outside a workflow,
    /// an unknown id, or an empty list, and rejects null or more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids.
    /// </description></item>
    /// <item><description>
    /// The list pages newest first with no duplicate and no gap, every filter matches exactly, the attributes on the
    /// run's current segment, and the count stops at its limit. A page size below 1 is rejected, and one above the
    /// cap is clamped.
    /// </description></item>
    /// <item><description>
    /// The retention sweep deletes the row with the run's last segment, also when one sweep deletes every segment of
    /// the run. A workflow whose <c>$run</c> value is not the run id in canonical lowercase form is no segment of it.
    /// </description></item>
    /// <item><description>
    /// A reconcile deletes the row of a run that is gone, adds a dirty row for an indexed run without one, and marks a
    /// clean live row whose segment has a member that ended after the row's refresh time and before the given cutoff,
    /// each up to its limit, and leaves every other row as it is. Reconciles on several hosts at once all succeed, and
    /// together they delete each gone run's row once and add each missing row once.
    /// </description></item>
    /// </list>
    /// A store that declares it also implements <see cref="IRunIndexStore"/>. A store that does not implement the
    /// interface leaves it undeclared, and the clauses are skipped.
    /// </summary>
    RunSummary = 1 << 21,

    /// <summary>
    /// The store overrides <see cref="IJobStore.ListPurgeWalksAsync"/>. Declaring it proves a purge call that
    /// reaches the end of its class without filling its batch records its cutoff as the walk's wrap, that a call
    /// that fills its batch keeps the last wrap, that a single call with an earlier cutoff than the walk's keeps
    /// it too, and that each class has its own walk; without it the clauses certify only that the default lists
    /// nothing.
    /// </summary>
    PurgeWalks = 1 << 22,
}
