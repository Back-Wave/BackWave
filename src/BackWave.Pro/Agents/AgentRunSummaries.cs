using BackWave.Storage;

namespace BackWave.Pro.Agents;

internal static class AgentRunSummaries
{
    public static RunSummaryValues Started(AgentSeed seed) => new()
    {
        RunId = seed.RunId,
        Segment = seed.RunId,
        Agent = seed.Definition,
        Version = seed.Version,
        Principal = Storable(seed.Principal),
        Subject = Storable(seed.Subject),
        ParentRunId = ParentOf(seed),
        Status = (int)AgentRunStatus.Running,
        StartedAt = seed.StartedAt,
    };

    public static RunSummaryValues Of(AgentSeed seed, Guid segment, RunProjection projection, BudgetHold? hold) => Started(seed) with
    {
        Segment = segment,
        Status = (int)projection.Status,
        WaitReason = (int?)projection.Wait?.Reason,
        WaitingSince = projection.WaitingSince,
        Attention = NeedsAttention(projection.Status, projection.Wait?.Reason),
        FailureReason = Cut(Storable(projection.FailureReason)),
        NodeExecutions = projection.Nodes,
        EndedAt = projection.EndedAt,
        BudgetHold = projection is { Status: AgentRunStatus.Waiting, Wait.Reason: AgentWaitReason.BudgetExhausted, WaitingSince: { } since } && hold is not null
            ? new RunSummaryBudgetHold
            {
                Effect = hold.Effect, ScopeKey = hold.Scope.Key, ScopeValue = hold.Scope.Value!, Unit = hold.Unit, Bound = hold.Bound, Since = since,
            }
            : null,
    };

    public static bool Fits(RunSummaryBudgetHold hold, StoreBounds bounds)
        => new[] { hold.Effect, hold.ScopeKey, hold.ScopeValue, hold.Unit }.All(text => text.Length <= bounds.MaxGovernanceTextLength);

    public static DateTimeOffset? DueAt(IEnumerable<RunSlot> touched, RunProjection projection)
        => projection.EndedAt is not null
            ? null
            : touched
                .Select(slot => slot.Job)
                .Where(job => job.State is JobState.Scheduled or JobState.Leased && job.DueTime != AgentRuns.NeverDue)
                .Select(job => (DateTimeOffset?)job.DueTime)
                .Min();

    public static bool NeedsAttention(AgentRunStatus status, AgentWaitReason? wait)
        => status == AgentRunStatus.Failed
            || (status == AgentRunStatus.Waiting
                && wait is AgentWaitReason.Approval or AgentWaitReason.Paused or AgentWaitReason.Quarantined or AgentWaitReason.BudgetExhausted);

    public static RunSummaryFilter Filter(AgentRunFilter filter) => new()
    {
        Agent = filter.Agent,
        Status = (int?)filter.Status,
        WaitReason = (int?)filter.WaitReason,
        Attention = filter.NeedsAttention,
        ParentRunId = filter.ParentRunId,
        Attributes = [.. filter.Attributes.Select(pair => new RunAttribute(pair.Key, pair.Value))],
    };

    public static AgentRunCounts Counts(IReadOnlyList<RunSummaryGroupCount> groups, long maxCount, long maxRead)
    {
        var read = groups.Sum(group => group.Count);
        var cut = read > maxRead;
        AgentRunCount Count(long count) => new(Math.Min(count, maxCount), cut || count > maxCount);
        return new AgentRunCounts(
            Count(read),
            Count(groups.Where(group => group.Attention).Sum(group => group.Count)),
            Enum.GetValues<AgentRunStatus>().ToDictionary(status => status, status => Count(groups.Where(group => group.Status == (int)status).Sum(group => group.Count))),
            Enum.GetValues<AgentWaitReason>().ToDictionary(
                reason => reason, reason => Count(groups.Where(group => group.WaitReason == (int)reason).Sum(group => group.Count))));
    }

    public static AgentRunSummary View(RunSummaryRow row)
    {
        var summary = row.Summary;
        return new AgentRunSummary
        {
            RunId = summary.RunId,
            Agent = summary.Agent,
            Version = summary.Version,
            Principal = summary.Principal,
            Subject = summary.Subject,
            ParentRunId = summary.ParentRunId,
            Status = (AgentRunStatus)summary.Status,
            Wait = summary.WaitReason is { } reason ? new AgentRunWait((AgentWaitReason)reason, summary.WaitingSince) : null,
            NeedsAttention = summary.Attention,
            FailureReason = summary.FailureReason,
            NodeExecutions = summary.NodeExecutions,
            StartedAt = summary.StartedAt,
            EndedAt = summary.EndedAt,
            RefreshedAt = row.RefreshedAt,
            BudgetHold = HoldOf(summary),
        };
    }

    private static BudgetHold? HoldOf(RunSummaryValues summary)
        => summary is { WaitReason: (int)AgentWaitReason.BudgetExhausted, WaitingSince: { } since, BudgetHold: { } hold } && hold.Since == since
            ? new BudgetHold(hold.Effect, AgentBudgetScope.Stored(hold.ScopeKey, hold.ScopeValue), hold.Unit, hold.Bound)
            : null;

    private static Guid? ParentOf(AgentSeed seed) => seed.Chain is [.., var parent] ? parent.RunId : null;

    // Postgres text holds no NUL, and Npgsql's strict UTF-8 encoder refuses an unpaired surrogate.
    private static string? Storable(string? text)
    {
        if (text is null)
        {
            return null;
        }
        var chars = text.ToCharArray();
        for (var i = 0; i < text.Length; i++)
        {
            var unpaired = char.IsHighSurrogate(text[i])
                ? i + 1 == text.Length || !char.IsLowSurrogate(text[i + 1])
                : char.IsLowSurrogate(text[i]) && (i == 0 || !char.IsHighSurrogate(text[i - 1]));
            if (unpaired || text[i] == '\0')
            {
                chars[i] = '\uFFFD';
            }
        }
        return new string(chars);
    }

    private static string? Cut(string? reason)
    {
        if (reason is null || reason.Length <= RunSummaryValues.MaxFailureReasonLength)
        {
            return reason;
        }
        var length = char.IsHighSurrogate(reason[RunSummaryValues.MaxFailureReasonLength - 1])
            ? RunSummaryValues.MaxFailureReasonLength - 1
            : RunSummaryValues.MaxFailureReasonLength;
        return reason[..length];
    }
}
