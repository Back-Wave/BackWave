using System.Buffers;
using System.Text;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IAgentRunSummaryStore</c>, like
/// <see cref="IRunIndexStore"/>) that keeps one summary row per agent run, so an operator's console can filter,
/// count, and page runs by status without reading each run's slots. BackWave Agents writes the rows: a run start
/// creates its row through <see cref="IRunIndexStore.StartRunAsync"/>, each change to the run marks the row dirty
/// with <see cref="MarkRunsDirtyAsync"/>, and a refresher claims the rows that need a refresh with
/// <see cref="ClaimDirtyRunSummariesAsync"/>, reads the runs of the claimed rows, and stores what it read with
/// <see cref="WriteRunSummariesAsync"/>. A write also stores the slot the next read of the run starts from
/// (<see cref="RunSummaryWrite.WalkFrom"/>), and a claim returns it, so the refresher reads only that slot and the
/// slots after it with <see cref="ReadMembersAsync"/>: a read costs the slots that changed, not the run's length. A row
/// with no such slot, for example a row a run start or a reconcile added, and a row whose slot a purge has taken, it
/// reads in full with <see cref="ReadRunMembersAsync"/>. A row whose run the refresher cannot read it sets aside with
/// <see cref="SetAsideRunSummaryAsync"/>, so that row does not keep the rows behind it from a refresh.
/// <para>
/// A row is a cache. It holds what the refresher last read, so a list lags the run itself. BackWave Agents makes a
/// refresher pass every 2 seconds on each host. Through <see cref="DirtyRunSummaryQuery.RefreshedBefore"/>, a pass
/// reads a changed run only when its row was last refreshed more than 3 seconds before, so a change shows within about
/// 5 seconds while the refresher keeps up. Through <see cref="DirtyRunSummaryQuery.StaleBefore"/>, a pass also reads a
/// live run whose row was written with a due time, once 5 minutes have passed since the later of that due time and the
/// row's last write or claim, so a change whose mark was lost shows then. A run that waits with no due time, for
/// example for a signal or a child run without a deadline, costs no read until a change marks its row, or until the
/// hourly <see cref="ReconcileRunSummariesAsync"/> finds that a member of its segment ended after its refresh. A claim
/// sets the refresh time of the rows it returns, so for the next 3 seconds the passes of other hosts skip those rows,
/// and the hosts split the rows that need a refresh instead of each one reading all of them. Each row carries two
/// counters: the dirty version, which every mark increments, and the clean version, the dirty version that the stored
/// values were read at. A row is dirty while its dirty version is greater than its clean version. A write at an older
/// version than the row already holds is refused, so a slow refresher never puts back a summary read before a later
/// mark. Two refreshers that read a row at the same version can both write it, so the slower one can put back its
/// older read until a mark or a stale refresh reads the run again.
/// </para>
/// <para>
/// A row lives as long as its run: the retention sweep deletes it in the same transaction as the run index rows of
/// the run's last segment, the last workflow that holds the index row <see cref="RunAttribute.RunKey"/> = the run id.
/// <see cref="SetAsideRunSummaryAsync"/> deletes a row that outlived that segment, for example one that the retention
/// sweep of a store version that kept no summaries left behind. A store that implements this interface also
/// implements <see cref="IRunIndexStore"/>.
/// </para>
/// <para>
/// During a rolling deploy, a node of an earlier BackWave version can start a run without its row, and its retention
/// sweep can delete a run's last segment without deleting the run's row. BackWave Agents calls
/// <see cref="ReconcileRunSummariesAsync"/> on every host when the host starts and then once an hour, so within an
/// hour such a run lists as it should: the row of a run that is gone is deleted, and a run without a row gets one,
/// which the refresher then reads. The same call marks a row whose run has a slot in its current segment that ended
/// after the row's refresh, so a change that ends such a slot shows within about an hour too, also when a node of an
/// earlier version or a host that died made it with no mark.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IAgentRunSummaryStore
{
    /// <summary>
    /// Stores each of <paramref name="writes"/> as the row of its run, read at its dirty version, and sets the row's
    /// refresh time to <paramref name="now"/>. Each write is decided on its own. A write is refused, and its row is left
    /// as it is, when the row already holds values read at the write's version or later and has been marked since that
    /// version. It is also refused when its version is above the row's dirty version, a version no read of the row
    /// returned, and when the run has no row: a write never creates one. An accepted write sets the clean version to the
    /// write's version, so the row stays dirty when a mark came after that version was read.
    /// <para>
    /// An accepted write also sets the instant from which the clean row can go stale: the later of
    /// <see cref="RunSummaryWrite.DueAt"/> and <paramref name="now"/>, or none when the due time is null. A row with no
    /// such instant is never stale, so only a mark brings its next refresh (see <see cref="ClaimDirtyRunSummariesAsync"/>).
    /// It also stores <see cref="RunSummaryWrite.WalkFrom"/> as given, null included, and the next claim of the row
    /// returns it.
    /// </para>
    /// <para>
    /// The store may apply the writes in one transaction or each on its own, so a failure can leave some rows written and
    /// not others. Each write is safe to apply alone, because the version check decides it.
    /// </para>
    /// </summary>
    /// <param name="writes">
    /// What the refresher read, at most <see cref="StoreBounds.MaxMonitorPageSize"/> writes, each of a different run.
    /// <see cref="RunSummaryValues.Validate"/> must accept each summary. Empty writes nothing.
    /// </param>
    /// <param name="now">
    /// The refresh time. Give an instant no later than the reads of the summaries, so a member that ended after a read
    /// also ended after the refresh time and <see cref="ReconcileRunSummariesAsync"/> can find it.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// One value for each write, in the order of <paramref name="writes"/>: true when the row now holds the write's
    /// values, false when the write was refused.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="writes"/> or one of its writes is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="writes"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> writes or two writes of one
    /// run, or a summary is not valid (see <see cref="RunSummaryValues.Validate"/>). Nothing is written.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A write's version is less than 1. Nothing is written.</exception>
    ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
        IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads in one statement the members of every workflow that holds the run index row
    /// <see cref="RunAttribute.RunKey"/> = one of <paramref name="runIds"/> in canonical lowercase form: each member as
    /// <see cref="IJobStore.GetJobAsync"/> returns it but with no tags and no output on the job, whether an edge of its
    /// workflow ends at it, and its output when it succeeded. The members of one workflow come in enqueue order
    /// (<see cref="JobRecord.Sequence"/>); runs and workflows come in no set order. A run that no workflow indexes
    /// reads nothing.
    /// </summary>
    /// <param name="runIds">The runs, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Empty reads nothing.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The members of the runs' workflows.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="runIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is read.
    /// </exception>
    ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads in one statement the jobs with the ids in <paramref name="jobIds"/> that are members of a workflow: each job
    /// as <see cref="IJobStore.GetJobAsync"/> returns it but with no tags and no output on the job, and its output when
    /// it succeeded. An id with no job, and a job that is not a member of a workflow, read nothing. Jobs come in no set
    /// order.
    /// </summary>
    /// <param name="jobIds">The jobs, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Empty reads nothing.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The jobs that exist and are workflow members, each once.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="jobIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is read.
    /// </exception>
    ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the rows of <paramref name="runIds"/> dirty: it increments the dirty version of each row once, also when
    /// <paramref name="runIds"/> repeats an id. An id of a run with no row is skipped. Each row is marked on its own,
    /// so a failure can leave some rows marked and not others; a mark is only a request to read the run again.
    /// </summary>
    /// <param name="runIds">The runs, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Empty marks nothing.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the rows are marked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="runIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is marked.
    /// </exception>
    ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the rows of <paramref name="runIds"/> that are clean and have no end time stale at once: each such row's
    /// stale instant becomes <see cref="DateTimeOffset.MinValue"/>, so <see cref="ClaimDirtyRunSummariesAsync"/>
    /// returns it with the stale rows, after every dirty row and before every other stale row. Its values, versions,
    /// and refresh time stay as they are, so a write at its version after the claim is accepted. A dirty row, a row
    /// with an end time, and an id of a run with no row are left as they are. Use it for runs that may have changed
    /// with no mark, so that reading them waits behind the runs that marks name.
    /// </summary>
    /// <param name="runIds">The runs, at most <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Empty changes nothing.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the rows are stale.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="runIds"/> holds more than <see cref="StoreBounds.MaxMonitorPageSize"/> ids. Nothing is changed.
    /// </exception>
    ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets aside the row of run <paramref name="runId"/>, which a refresher could not refresh. When no workflow holds
    /// the run index row <see cref="RunAttribute.RunKey"/> = the run id in canonical lowercase form, the run is gone
    /// and the row is deleted. Otherwise only the row's refresh time is set to <paramref name="now"/>, so
    /// <see cref="ClaimDirtyRunSummariesAsync"/> returns a dirty row after the dirty rows refreshed before
    /// <paramref name="now"/>; its values, versions, and stale instant stay as they are, so a dirty row stays dirty.
    /// An id with no row changes nothing.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="now">The refresh time of a row that is kept.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>True when the row was deleted; false when it was kept, or when the run has no row.</returns>
    ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings the rows in line with the runs: deletes up to <paramref name="limit"/> rows whose run no workflow indexes
    /// under <see cref="RunAttribute.RunKey"/> = the run id in canonical lowercase form, and adds a row for up to
    /// <paramref name="limit"/> runs that a workflow indexes that way and that have no row. Apart from the marks below,
    /// every other row stays as it is. An added row is dirty at dirty version 1 with clean version 0 and the refresh time
    /// <see cref="DateTimeOffset.MinValue"/>, a placeholder no refresh writes, so
    /// <see cref="ClaimDirtyRunSummariesAsync"/> returns it before the other dirty rows and a refresher reads the run
    /// and writes its values. Until then the row takes its values from the newest workflow that indexes the run and
    /// has a name that is not empty: that name as its agent, that workflow as its segment, and its creation time as its
    /// start time. Its version, status, and node executions are 0, and it has no other value. A run with no such
    /// workflow gets no row.
    /// <para>
    /// The call also marks up to <paramref name="limit"/> rows as <see cref="MarkRunsDirtyAsync"/> does: each clean row
    /// with no end time whose segment, the workflow <see cref="RunSummaryValues.Segment"/>, has a member whose
    /// <see cref="JobRecord.TerminalAt"/> is later than the row's refresh time and earlier than
    /// <paramref name="endedBefore"/>. The refresher can have read the run before such a member ended, so the run can
    /// have changed with no mark that says so: the host that ended the member stopped before it wrote its marks, or it
    /// runs a version that writes none. A row whose mark a live host has yet to write is marked too, which costs one
    /// more refresh of the run.
    /// </para>
    /// <para>
    /// A call is safe to repeat and to run on several hosts at once. A row that a run start or another call adds
    /// first stays as that writer wrote it, and this call does not count it. While any count equals
    /// <paramref name="limit"/>, more rows can need the same change, so call it again with the same
    /// <paramref name="endedBefore"/>. A row the call marks is dirty, and a refresh after the call starts gives it a
    /// refresh time later than <paramref name="endedBefore"/>, so the repeated calls end.
    /// </para>
    /// </summary>
    /// <param name="limit">The most rows to delete, the most rows to add, and the most rows to mark. At least 1.</param>
    /// <param name="endedBefore">
    /// Only a member that ended before this instant makes the call mark its row. Give every call of one reconcile the
    /// same instant, at or before the first call, so the repeated calls end.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>How many rows the call deleted, added, and marked.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1. Nothing is changed.</exception>
    ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims up to <see cref="DirtyRunSummaryQuery.Limit"/> rows that need a refresh, and in the same write sets the
    /// refresh time of each row it returns to <paramref name="now"/>. It takes first the dirty rows refreshed before
    /// <see cref="DirtyRunSummaryQuery.RefreshedBefore"/>, the row refreshed longest ago first. Then it takes the stale
    /// rows: the live rows (<see cref="RunSummaryValues.EndedAt"/> null) that are clean and whose stale instant is
    /// before <see cref="DirtyRunSummaryQuery.StaleBefore"/>, the earliest stale instant first. An accepted
    /// <see cref="WriteRunSummariesAsync"/> sets that instant, and a row whose last write gave no due time has none.
    /// A stale row comes back with a dirty version equal to its clean version, and a write at that version is
    /// accepted while no mark came after it.
    /// <para>
    /// A claim does not wait for a row that a concurrent claim or another write holds: it skips that row, and a later
    /// claim can take it. A claimed row has the refresh time <paramref name="now"/>, and a claimed stale row also has
    /// the stale instant <paramref name="now"/>, so a later claim skips it too while that claim's
    /// <see cref="DirtyRunSummaryQuery.RefreshedBefore"/> and <see cref="DirtyRunSummaryQuery.StaleBefore"/> are at or
    /// before <paramref name="now"/>. So callers on several hosts get disjoint rows and split the work. A claim
    /// changes only those two instants: the values and both versions stay as they are, so a claimed dirty row stays
    /// dirty until a write cleans it, and a claim with no write after it only delays the next refresh of the row.
    /// </para>
    /// </summary>
    /// <param name="query">Which rows to claim, and how many.</param>
    /// <param name="now">The refresh time that the claimed rows get.</param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    /// <returns>The claimed rows, dirty ones first.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="DirtyRunSummaryQuery.Limit"/> is less than 1. Nothing is claimed.</exception>
    ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of the rows that match <see cref="RunSummaryQuery.Filter"/>, newest first: by
    /// <see cref="RunSummaryValues.StartedAt"/> descending, then by run id descending in the store's native sort order of
    /// the id, which need not be <see cref="Guid.CompareTo(Guid)"/>. A page holds only rows after
    /// <see cref="RunSummaryQuery.After"/> in that order, never the row it names, so paging from null to a short
    /// page returns every matching row once.
    /// </summary>
    /// <param name="query">The filter, the position, and the page size.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Up to <see cref="RunSummaryQuery.Limit"/> rows; empty past the last.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="RunSummaryQuery.Limit"/> is less than 1.</exception>
    ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the rows that match <paramref name="filter"/>, and stops at <paramref name="limit"/>: it returns the
    /// count when it is less than <paramref name="limit"/>, else <paramref name="limit"/>.
    /// </summary>
    /// <param name="filter">The rows to count.</param>
    /// <param name="limit">The most rows to count, at least 1.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The count, at most <paramref name="limit"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the rows that match <paramref name="filter"/> in groups, one group for each set of
    /// <see cref="RunSummaryValues.Status"/>, <see cref="RunSummaryValues.WaitReason"/>, and
    /// <see cref="RunSummaryValues.Attention"/> that a counted row holds. It reads at most <paramref name="limit"/>
    /// matching rows, in no set order: when more rows match, the groups count <paramref name="limit"/> of them, so their
    /// counts add up to <paramref name="limit"/>.
    /// </summary>
    /// <param name="filter">The rows to count.</param>
    /// <param name="limit">The most rows to read, at least 1.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>One group for each set of values that a counted row holds, in no set order; empty when no row matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default);
}

/// <summary>One group of <see cref="IAgentRunSummaryStore.CountRunSummaryGroupsAsync"/>: the values its rows share, and how many it counted.</summary>
/// <param name="Status">The <see cref="RunSummaryValues.Status"/> code of the group's rows.</param>
/// <param name="WaitReason">The <see cref="RunSummaryValues.WaitReason"/> code of the group's rows, or null when they hold none.</param>
/// <param name="Attention">The <see cref="RunSummaryValues.Attention"/> of the group's rows.</param>
/// <param name="Count">The rows of the group that were counted, at least 1.</param>
public readonly record struct RunSummaryGroupCount(int Status, int? WaitReason, bool Attention, long Count);

/// <summary>What one <see cref="IAgentRunSummaryStore.ReconcileRunSummariesAsync"/> call changed.</summary>
/// <param name="Deleted">The rows it deleted because their run was gone.</param>
/// <param name="Added">The rows it added for runs that had none.</param>
/// <param name="Marked">The rows it marked dirty because a member of their segment ended after their refresh.</param>
public readonly record struct RunSummaryReconcileResult(int Deleted, int Added, int Marked);

/// <summary>
/// What a run's summary row holds. The store keeps each value as given and compares <see cref="Status"/>,
/// <see cref="WaitReason"/>, <see cref="Agent"/>, and <see cref="ParentRunId"/> exactly. BackWave Agents assigns the
/// status and wait reason codes.
/// </summary>
public sealed record RunSummaryValues
{
    /// <summary>The longest <see cref="FailureReason"/> a store keeps, in characters.</summary>
    public const int MaxFailureReasonLength = 512;

    /// <summary>The run. It is also the id of the run's first segment.</summary>
    public required Guid RunId { get; init; }

    /// <summary>
    /// The segment the run goes on in, as the refresher read it; the run id at its start. An attribute filter matches
    /// the run index rows of this segment.
    /// </summary>
    public required Guid Segment { get; init; }

    /// <summary>The run's agent. 1 to <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public required string Agent { get; init; }

    /// <summary>The version of the agent's definition the run started on.</summary>
    public required int Version { get; init; }

    /// <summary>Who started the run, or null. At most <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public string? Principal { get; init; }

    /// <summary>What the run is about, or null. At most <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public string? Subject { get; init; }

    /// <summary>For a child run, the run whose node started it; null for a run an app started.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>The run's status code.</summary>
    public required int Status { get; init; }

    /// <summary>The code of what the run waits for, or null when it does not wait.</summary>
    public int? WaitReason { get; init; }

    /// <summary>When the run began to wait, or null when it does not wait.</summary>
    public DateTimeOffset? WaitingSince { get; init; }

    /// <summary>True when an operator needs to act on the run.</summary>
    public bool Attention { get; init; }

    /// <summary>Why the run failed, or null. At most <see cref="MaxFailureReasonLength"/> characters.</summary>
    public string? FailureReason { get; init; }

    /// <summary>The node executions the run has started.</summary>
    public int NodeExecutions { get; init; }

    /// <summary>When the run started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the run ended, or null while it goes on. A row with no end is live.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// The budget that held the run when the refresher read it, or null when no budget held it or the refresher could
    /// not name the budget. The store keeps it as given, each value of it, and a write with a null hold clears the
    /// hold the row had. No filter or count reads it.
    /// </summary>
    public RunSummaryBudgetHold? BudgetHold { get; init; }

    /// <summary>Checks the values a store keeps against the store's bounds.</summary>
    /// <param name="bounds">The store's bounds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="bounds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="Agent"/> is empty or longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>,
    /// <see cref="Principal"/> or <see cref="Subject"/> is longer than it, <see cref="FailureReason"/> is longer than
    /// <see cref="MaxFailureReasonLength"/>, <see cref="NodeExecutions"/> is negative, a text of
    /// <see cref="BudgetHold"/> is null, empty, or longer than <see cref="StoreBounds.MaxGovernanceTextLength"/>, or a
    /// text value holds the NUL character U+0000, which some databases cannot store in text, or an unpaired UTF-16
    /// surrogate (a high surrogate that no low surrogate follows, or a low surrogate that no high surrogate comes
    /// before), which has no UTF-8 form.
    /// </exception>
    public void Validate(StoreBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        var max = bounds.MaxGovernanceTextLength;
        if (string.IsNullOrEmpty(Agent) || Agent.Length > max)
        {
            throw new ArgumentException($"A run summary's agent must be 1 to {max} characters; got {Agent?.Length ?? 0}.", nameof(Agent));
        }
        if (!IsStorable(Agent) || !IsStorable(Principal) || !IsStorable(Subject) || !IsStorable(FailureReason))
        {
            throw new ArgumentException(
                "A run summary's agent, principal, subject, and failure reason must not hold the NUL character or an unpaired UTF-16 surrogate.",
                nameof(Agent));
        }
        if (Principal?.Length > max || Subject?.Length > max)
        {
            throw new ArgumentException($"A run summary's principal and subject are at most {max} characters.", nameof(Principal));
        }
        if (FailureReason?.Length > MaxFailureReasonLength)
        {
            throw new ArgumentException(
                $"A run summary's failure reason is at most {MaxFailureReasonLength} characters; got {FailureReason.Length}.", nameof(FailureReason));
        }
        if (NodeExecutions < 0)
        {
            throw new ArgumentException($"A run summary's node executions must not be negative; got {NodeExecutions}.", nameof(NodeExecutions));
        }
        if (BudgetHold is { } hold)
        {
            foreach (var (name, text) in new[] { ("effect", hold.Effect), ("scope key", hold.ScopeKey), ("scope value", hold.ScopeValue), ("unit", hold.Unit) })
            {
                if (string.IsNullOrEmpty(text) || text.Length > max || !IsStorable(text))
                {
                    throw new ArgumentException(
                        $"A run summary's budget hold {name} must be 1 to {max} characters with no NUL character or unpaired UTF-16 surrogate; got {text?.Length ?? 0} characters.",
                        nameof(BudgetHold));
                }
            }
        }
    }

    private static bool IsStorable(string? text)
    {
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var read) != OperationStatus.Done || rune.Value == 0)
            {
                return false;
            }
            rest = rest[read..];
        }
        return true;
    }
}

/// <summary>
/// The budget that held a run, as the refresher read the run: the governed effect that waits, the budget it waits for,
/// and the amount the effect asks that budget to reserve. It names the budget, not its numbers: a reader reads the
/// budget's limit and spend from <see cref="IBudgetStore"/> by the key that <see cref="ScopeKey"/>,
/// <see cref="ScopeValue"/>, and <see cref="Unit"/> make. <see cref="RunSummaryValues.Validate"/> checks each text
/// against the store's bounds.
/// </summary>
public sealed record RunSummaryBudgetHold
{
    /// <summary>The name of the effect that waits for the budget. 1 to <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public required string Effect { get; init; }

    /// <summary>
    /// The key of the budget's scope: a scope attribute key, or a reserved key that starts with <c>$</c>, for example
    /// <c>$run</c> or <c>$all</c>. 1 to <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.
    /// </summary>
    public required string ScopeKey { get; init; }

    /// <summary>
    /// The value of the budget's scope, for example a run id or a scope attribute value; <c>*</c> for the global
    /// budget. 1 to <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.
    /// </summary>
    public required string ScopeValue { get; init; }

    /// <summary>What the budget counts. 1 to <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</summary>
    public required string Unit { get; init; }

    /// <summary>The most the effect asks the budget to reserve, or null when the effect's parameters no longer parse.</summary>
    public long? Bound { get; init; }

    /// <summary>
    /// The <see cref="RunSummaryValues.WaitingSince"/> of the wait the refresher read this hold with. A reader that
    /// finds another wait time on the row reads a hold that a later write did not replace, and ignores it.
    /// </summary>
    public required DateTimeOffset Since { get; init; }
}

/// <summary>One row as <see cref="IAgentRunSummaryStore.ListRunSummariesAsync"/> reads it: its values and when they were read.</summary>
/// <param name="Summary">The values.</param>
/// <param name="RefreshedAt">
/// The row's refresh time: the time its last accepted write gave, or the time of a later claim or set-aside of the row.
/// </param>
public sealed record RunSummaryRow(RunSummaryValues Summary, DateTimeOffset RefreshedAt);

/// <summary>One member of a run's workflow, as <see cref="IAgentRunSummaryStore.ReadRunMembersAsync"/> reads it.</summary>
/// <param name="RunId">The run whose workflow holds the member.</param>
/// <param name="Job">
/// The member as <see cref="IJobStore.GetJobAsync"/> returns it, except that its tags are empty and its
/// <see cref="JobRecord.Output"/> is null: the output is in <paramref name="Output"/>.
/// </param>
/// <param name="HasParent">True when an edge of the member's workflow ends at it.</param>
/// <param name="Output">The member's output when it is <see cref="JobState.Succeeded"/> and has one; else null.</param>
public sealed record RunMember(Guid RunId, JobRecord Job, bool HasParent, ReadOnlyMemory<byte>? Output);

/// <summary>
/// One claimed row that needs a refresh: its run, its agent, the dirty version a refresh writes at, and the slot the
/// refresh starts its read from.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="Agent">The run's agent.</param>
/// <param name="Version">The row's dirty version when it was claimed.</param>
/// <param name="WalkFrom">
/// The <see cref="RunSummaryWrite.WalkFrom"/> of the row's last accepted write, or null when no accepted write gave one,
/// as for a row that a run start or a reconcile added.
/// </param>
public sealed record DirtyRunSummary(Guid RunId, string Agent, long Version, Guid? WalkFrom);

/// <summary>One write of <see cref="IAgentRunSummaryStore.WriteRunSummariesAsync"/>: what a refresher read of one run.</summary>
/// <param name="Summary">The run's values. The write is to the row of <see cref="RunSummaryValues.RunId"/>.</param>
/// <param name="Version">The row's dirty version as <see cref="IAgentRunSummaryStore.ClaimDirtyRunSummariesAsync"/> returned it.</param>
/// <param name="DueAt">
/// The earliest due time of the run's slots that are due or running, as the refresher read them, or null when the run
/// has none: it ended, or it waits with no due time. BackWave Agents does not count a slot due at
/// <see cref="DateTimeOffset.MaxValue"/>, the due time of a wait with no deadline.
/// </param>
/// <param name="WalkFrom">
/// The slot of the run that the next refresh starts its read from, or null when the next refresh is to read every
/// member of the run. The store keeps the id as given and does not check it.
/// </param>
public sealed record RunSummaryWrite(RunSummaryValues Summary, long Version, DateTimeOffset? DueAt, Guid? WalkFrom);

/// <summary>One job as <see cref="IAgentRunSummaryStore.ReadMembersAsync"/> reads it.</summary>
/// <param name="Job">
/// The job as <see cref="IJobStore.GetJobAsync"/> returns it, except that its tags are empty and its
/// <see cref="JobRecord.Output"/> is null: the output is in <paramref name="Output"/>.
/// </param>
/// <param name="Output">The job's output when it is <see cref="JobState.Succeeded"/> and has one; else null.</param>
public sealed record MemberRead(JobRecord Job, ReadOnlyMemory<byte>? Output);

/// <summary>Which rows <see cref="IAgentRunSummaryStore.ClaimDirtyRunSummariesAsync"/> claims.</summary>
public sealed record DirtyRunSummaryQuery
{
    /// <summary>Only the rows of these agents, compared ordinally; null for every agent.</summary>
    public IReadOnlyCollection<string>? Agents { get; init; }

    /// <summary>
    /// A dirty row refreshed at or after this instant is left out, so a caller reads a run that changes often at
    /// most once per interval it chooses. It does not apply to the clean rows that <see cref="StaleBefore"/> takes.
    /// </summary>
    public required DateTimeOffset RefreshedBefore { get; init; }

    /// <summary>
    /// A live clean row whose stale instant is before this instant needs a refresh too. The stale instant is the later
    /// of the due time and the refresh time that the row's last write gave, or the instant of the last claim that took
    /// the row as stale. A row whose last write gave no due time has none, and is never stale.
    /// </summary>
    public required DateTimeOffset StaleBefore { get; init; }

    /// <summary>The most rows to claim, at least 1. A larger value than <see cref="StoreBounds.MaxMonitorPageSize"/> is clamped down to it.</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>
/// Which rows a list or a count matches. Every value that is set must match, and every attribute must be a run index
/// row of the run's <see cref="RunSummaryValues.Segment"/>. Values compare ordinally and case-sensitively.
/// </summary>
public sealed record RunSummaryFilter
{
    /// <summary>The most attributes one filter takes: 8, as many as an agent run can carry.</summary>
    public const int MaxAttributes = 8;

    /// <summary>Only the runs of this agent.</summary>
    /// <exception cref="ArgumentException">
    /// The value holds the NUL character U+0000, which no stored agent holds and some databases cannot compare.
    /// </exception>
    public string? Agent
    {
        get => _agent;
        init
        {
            if (value?.Contains('\0') == true)
            {
                throw new ArgumentException("A run summary filter's agent must not hold the NUL character.", nameof(value));
            }
            _agent = value;
        }
    }

    /// <summary>Only the runs with this status code.</summary>
    public int? Status { get; init; }

    /// <summary>Only the runs that wait for this reason code.</summary>
    public int? WaitReason { get; init; }

    /// <summary>True for only the runs an operator needs to act on; false matches every run.</summary>
    public bool Attention { get; init; }

    /// <summary>Only the child runs that this run's nodes started.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>
    /// Only the runs whose current segment has every one of these run index rows. The filter keeps a copy, so a
    /// later change to the list given here does not change the filter.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="ArgumentException">
    /// The value holds more than <see cref="MaxAttributes"/> attributes, a null attribute, or an attribute whose key or
    /// value holds the NUL character U+0000, which some databases cannot compare.
    /// </exception>
    public IReadOnlyList<RunAttribute> Attributes
    {
        get => _attributes;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count > MaxAttributes)
            {
                throw new ArgumentException($"A run summary filter takes at most {MaxAttributes} attributes; got {value.Count}.", nameof(value));
            }
            if (value.Any(attribute => attribute is null))
            {
                throw new ArgumentException("A run summary filter's attributes must not hold a null attribute.", nameof(value));
            }
            if (value.Any(attribute => attribute.Key.Contains('\0') || attribute.Value.Contains('\0')))
            {
                throw new ArgumentException("A run summary filter's attribute keys and values must not hold the NUL character.", nameof(value));
            }
            _attributes = [.. value];
        }
    }

    private readonly string? _agent;
    private readonly RunAttribute[] _attributes = [];
}

/// <summary>One page of <see cref="IAgentRunSummaryStore.ListRunSummariesAsync"/>.</summary>
public sealed record RunSummaryQuery
{
    /// <summary>The rows to match.</summary>
    public RunSummaryFilter Filter { get; init; } = new();

    /// <summary>The last row of the previous page, or null for the first page.</summary>
    public RunSummaryCursor? After { get; init; }

    /// <summary>The most rows to read, at least 1. A larger value than <see cref="StoreBounds.MaxMonitorPageSize"/> is clamped down to it.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>A position in the newest-first order of run summaries: a row's start time and run id.</summary>
/// <param name="StartedAt">The row's <see cref="RunSummaryValues.StartedAt"/>.</param>
/// <param name="RunId">The row's <see cref="RunSummaryValues.RunId"/>.</param>
public readonly record struct RunSummaryCursor(DateTimeOffset StartedAt, Guid RunId);

internal static class RunSummaryArguments
{
    internal static void RequireStartOf(RunSummaryValues summary, Guid workflowId, StoreBounds bounds)
    {
        if (summary.RunId != workflowId || summary.Segment != workflowId)
        {
            throw new ArgumentException(
                $"The summary of run {workflowId} names run {summary.RunId} and segment {summary.Segment}; a start's summary names the started workflow as both.",
                nameof(summary));
        }
        if (summary.BudgetHold is not null)
        {
            throw new ArgumentException($"The summary of run {workflowId} has a budget hold; a start's summary has none.", nameof(summary));
        }
        summary.Validate(bounds);
    }

    internal static Guid[] MarkIds(IReadOnlyCollection<Guid> runIds, StoreBounds bounds) => RunIds(runIds, bounds, "A mark");

    internal static Guid[] ReadIds(IReadOnlyCollection<Guid> runIds, StoreBounds bounds) => RunIds(runIds, bounds, "A read of run members");

    internal static Guid[] MemberIds(IReadOnlyCollection<Guid> jobIds, StoreBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count > bounds.MaxMonitorPageSize)
        {
            throw new ArgumentException($"A read of members takes at most {bounds.MaxMonitorPageSize} job ids; got {jobIds.Count}.", nameof(jobIds));
        }
        return [.. jobIds.Distinct()];
    }

    internal static void RequireValidWrites(IReadOnlyList<RunSummaryWrite> writes, StoreBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Count > bounds.MaxMonitorPageSize)
        {
            throw new ArgumentException($"A write of run summaries takes at most {bounds.MaxMonitorPageSize} writes; got {writes.Count}.", nameof(writes));
        }
        var runs = new HashSet<Guid>();
        foreach (var write in writes)
        {
            ArgumentNullException.ThrowIfNull(write, nameof(writes));
            ArgumentNullException.ThrowIfNull(write.Summary, nameof(writes));
            write.Summary.Validate(bounds);
            ArgumentOutOfRangeException.ThrowIfLessThan(write.Version, 1, nameof(writes));
            if (!runs.Add(write.Summary.RunId))
            {
                throw new ArgumentException($"A write of run summaries holds run {write.Summary.RunId} twice.", nameof(writes));
            }
        }
    }

    internal static DateTimeOffset? StaleFrom(DateTimeOffset? dueAt, DateTimeOffset now) => dueAt is { } due ? (due > now ? due : now) : null;

    private static Guid[] RunIds(IReadOnlyCollection<Guid> runIds, StoreBounds bounds, string what)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (runIds.Count > bounds.MaxMonitorPageSize)
        {
            throw new ArgumentException($"{what} takes at most {bounds.MaxMonitorPageSize} run ids; got {runIds.Count}.", nameof(runIds));
        }
        return [.. runIds.Distinct()];
    }

    internal static int PageSize(int limit, StoreBounds bounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, nameof(limit));
        return Math.Min(limit, bounds.MaxMonitorPageSize);
    }
}
