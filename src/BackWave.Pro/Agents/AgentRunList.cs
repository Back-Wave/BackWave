namespace BackWave.Pro.Agents;

/// <summary>
/// Which runs <see cref="AgentMonitor.ListRunsAsync"/> lists and <see cref="AgentMonitor.CountRunsAsync"/> and
/// <see cref="AgentMonitor.CountRunsByStatusAsync"/> count. A run matches when it matches every value that is set; the
/// default filter matches every run.
/// </summary>
public sealed record AgentRunFilter
{
    /// <summary>
    /// Only runs of this agent, by its name as <see cref="AgentRun.Agent"/> shows it, compared ordinally and
    /// case-sensitively; null for every agent. A name that holds the NUL character (U+0000) makes the list and the
    /// count throw <see cref="ArgumentException"/>.
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>Only runs with this status; null for every status.</summary>
    public AgentRunStatus? Status { get; init; }

    /// <summary>Only waiting runs that wait for this reason; null for every run.</summary>
    public AgentWaitReason? WaitReason { get; init; }

    /// <summary>
    /// When true, only the runs that need a person: a failed run, and a run that waits for an approval, a paused
    /// run, a quarantined run, and a run whose budget ran out. When false, runs are not filtered by it.
    /// </summary>
    public bool NeedsAttention { get; init; }

    /// <summary>Only the child runs that a node of this run started, not their own children; null for every run.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>
    /// Only runs that carry every one of these scope attributes. A child run carries the attributes of the runs above
    /// it. Empty for every run.
    /// </summary>
    public ScopeAttributes Attributes { get; init; } = ScopeAttributes.Empty;
}

/// <summary>Which page of runs <see cref="AgentMonitor.ListRunsAsync"/> reads.</summary>
public sealed record AgentRunListQuery
{
    /// <summary>The runs to list. Defaults to every run, and null lists every run too.</summary>
    public AgentRunFilter Filter { get; init; } = new();

    /// <summary>The <see cref="AgentRunPage.Next"/> of the previous page, or null for the first page.</summary>
    public AgentRunCursor? After { get; init; }

    /// <summary>The most runs in the page, from 1 to the store's largest monitor page. Defaults to 50.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>Where a page of runs ends: the start time and the id of its last run.</summary>
/// <param name="StartedAt">When the last run of the page started.</param>
/// <param name="RunId">The last run of the page.</param>
public readonly record struct AgentRunCursor(DateTimeOffset StartedAt, Guid RunId);

/// <summary>One page of runs, newest first, as <see cref="AgentMonitor.ListRunsAsync"/> reads it.</summary>
/// <param name="Runs">
/// The runs, by start time descending, then by run id descending in the store's own order of ids. SQL Server and
/// Oracle compare ids as their native id types, so that order can differ from <see cref="Guid.CompareTo(Guid)"/>.
/// </param>
/// <param name="Next">
/// The <see cref="AgentRunListQuery.After"/> of the next page, or null when this page is the last. A run that starts or
/// a change that the refresher reads after this page can still add a run to the next page or take one from it.
/// </param>
public sealed record AgentRunPage(IReadOnlyList<AgentRunSummary> Runs, AgentRunCursor? Next);

/// <summary>How many runs match a filter, as <see cref="AgentMonitor.CountRunsAsync"/> counts them.</summary>
/// <param name="Count">The runs that match, at most <see cref="AgentMonitor.MaxCount"/>.</param>
/// <param name="AtLeast">
/// True when more runs may match than <paramref name="Count"/>: more than <see cref="AgentMonitor.MaxCount"/> matched, or
/// <see cref="AgentMonitor.CountRunsByStatusAsync"/> read <see cref="AgentMonitor.MaxRunsCountedByStatus"/> runs and stopped.
/// </param>
public readonly record struct AgentRunCount(long Count, bool AtLeast);

/// <summary>
/// How many runs that match a filter have each status and each wait reason, and how many need a person, as
/// <see cref="AgentMonitor.CountRunsByStatusAsync"/> counts them. Each count stops at <see cref="AgentMonitor.MaxCount"/>,
/// as a <see cref="AgentMonitor.CountRunsAsync"/> count does. When more than
/// <see cref="AgentMonitor.MaxRunsCountedByStatus"/> runs match, every count reports <see cref="AgentRunCount.AtLeast"/>.
/// </summary>
/// <param name="All">Every run that matches: the count that <see cref="AgentMonitor.CountRunsAsync"/> gives for the same filter.</param>
/// <param name="NeedsAttention">
/// The runs that need a person. While at most <see cref="AgentMonitor.MaxRunsCountedByStatus"/> runs match, this is
/// the count that <see cref="AgentMonitor.CountRunsAsync"/> gives for the filter with
/// <see cref="AgentRunFilter.NeedsAttention"/> set.
/// </param>
/// <param name="ByStatus">
/// The runs with each status, with every <see cref="AgentRunStatus"/> as a key; a status that no run has counts 0.
/// </param>
/// <param name="ByWaitReason">
/// The waiting runs that wait for each reason, with every <see cref="AgentWaitReason"/> as a key; a reason that no run
/// waits for counts 0.
/// </param>
public sealed record AgentRunCounts(
    AgentRunCount All,
    AgentRunCount NeedsAttention,
    IReadOnlyDictionary<AgentRunStatus, AgentRunCount> ByStatus,
    IReadOnlyDictionary<AgentWaitReason, AgentRunCount> ByWaitReason);

/// <summary>What a waiting run waits for, as its summary shows it.</summary>
/// <param name="Reason">Why it waits.</param>
/// <param name="Since">When it began to wait, or null when the summary does not know.</param>
public sealed record AgentRunWait(AgentWaitReason Reason, DateTimeOffset? Since);

/// <summary>
/// One run as <see cref="AgentMonitor.ListRunsAsync"/> lists it. The values are what the summary refresher last read
/// from the run, at <see cref="RefreshedAt"/>, so they lag the run itself. After a change, the refresher reads the run
/// again at its first pass more than 3 seconds after <see cref="RefreshedAt"/>. It makes a pass every 2 seconds, so
/// the lag is about 5 seconds at most while it keeps up; <see cref="AgentMonitor.ListRunsAsync"/> says when it does
/// not. A change the refresher was not told of, after a host died or from a node of an earlier version, shows only
/// while <see cref="EndedAt"/> is null, at the earlier of two points: 5 minutes after <see cref="RefreshedAt"/> or
/// after the due time of the slot the run had due or running then, whichever is later; and, when a slot of the run's
/// current segment ended after <see cref="RefreshedAt"/>, the first hourly reconcile on any host after the slot
/// ended. A run that had no slot due or running, for example while it waited for a signal with no deadline, has only
/// the second. A placeholder row, which a Postgres upgrade or the hourly reconcile adds for a run that had none, lists
/// the run as <see cref="AgentRunStatus.Running"/> with <see cref="Version"/> 0 and <see cref="RefreshedAt"/> at
/// <see cref="DateTimeOffset.MinValue"/> until the refresher reads the run. Only a host that registers the run's agent
/// reads it, so the placeholder of a run whose agent no host registers stays until the retention sweep deletes it.
/// <see cref="IAgentClient.GetRunAsync"/> reads the run as it is now.
/// </summary>
public sealed record AgentRunSummary
{
    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The run's agent.</summary>
    public required string Agent { get; init; }

    /// <summary>The version of the agent's definition the run started on, or 0 in a placeholder row the refresher has not read.</summary>
    public required int Version { get; init; }

    /// <summary>
    /// Who started the run, as <see cref="AgentStartOptions.Principal"/> named them, with each NUL character (U+0000)
    /// and each unpaired surrogate replaced by U+FFFD, the replacement character; or null.
    /// </summary>
    public string? Principal { get; init; }

    /// <summary>
    /// What the run is about, as <see cref="AgentStartOptions.Subject"/> named it, with each NUL character (U+0000)
    /// and each unpaired surrogate replaced by U+FFFD, the replacement character; or null.
    /// </summary>
    public string? Subject { get; init; }

    /// <summary>For a child run, the run whose node started it; null for a run an app started.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>Where the run was.</summary>
    public required AgentRunStatus Status { get; init; }

    /// <summary>What the run waited for, or null when it did not wait.</summary>
    public AgentRunWait? Wait { get; init; }

    /// <summary>
    /// True when the run needs a person: it failed, or it waits for an approval, a lift of a disable, a release of a
    /// quarantine, or a raise of a budget.
    /// </summary>
    public bool NeedsAttention { get; init; }

    /// <summary>
    /// Why the run failed, or null when it did not fail. It is cut to its first 512 characters, or to 511 when the
    /// 512th is the first half of a surrogate pair, and each NUL character (U+0000) and each unpaired surrogate in it is
    /// replaced by U+FFFD, the replacement character.
    /// </summary>
    public string? FailureReason { get; init; }

    /// <summary>The node executions the run had counted.</summary>
    public int NodeExecutions { get; init; }

    /// <summary>When the run started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the run ended, or null when it had not ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// When these values were read from the run: by the refresher, or by the run's start until the refresher first
    /// reads it. A placeholder row the refresher has not read holds <see cref="DateTimeOffset.MinValue"/>. The refresher
    /// also sets it when it takes the run for a read and when it cannot read the run, so after a failed read the values
    /// can be older than this time.
    /// </summary>
    public required DateTimeOffset RefreshedAt { get; init; }

    /// <summary>The governed step a budget held the run at when the refresher read it, or null.</summary>
    internal BudgetHold? BudgetHold { get; init; }
}
