namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IAgentRunSummaryStore
{
    private readonly Dictionary<Guid, SummaryRow> _runSummaries = [];

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
        IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        RunSummaryArguments.RequireValidWrites(writes, _bounds);
        lock (_gate)
        {
            var accepted = new bool[writes.Count];
            for (var i = 0; i < writes.Count; i++)
            {
                var write = writes[i];
                if (!_runSummaries.TryGetValue(write.Summary.RunId, out var row) || !row.AcceptsWriteAt(write.Version))
                {
                    continue;
                }
                _runSummaries[write.Summary.RunId] = row with
                {
                    Summary = write.Summary, CleanVersion = write.Version, RefreshedAt = now,
                    StaleFrom = RunSummaryArguments.StaleFrom(write.DueAt, now), WalkFrom = write.WalkFrom,
                };
                accepted[i] = true;
            }
            return ValueTask.FromResult<IReadOnlyList<bool>>(accepted);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.ReadIds(runIds, _bounds);
        lock (_gate)
        {
            var members = new List<RunMember>();
            foreach (var runId in ids)
            {
                if (!_runIndex.TryGetValue((RunAttribute.RunKey, runId.ToString("D")), out var workflows))
                {
                    continue;
                }
                foreach (var workflowId in workflows)
                {
                    var gated = (_workflowEdges.TryGetValue(workflowId, out var edges) ? edges : []).Select(edge => edge.Child).ToHashSet();
                    members.AddRange(_jobs.Values
                        .Where(job => job.WorkflowId == workflowId)
                        .OrderBy(job => job.Sequence)
                        .Select(job => new RunMember(
                            runId, job with { Tags = JobTags.Empty, Output = null }, gated.Contains(job.JobId),
                            job.State == JobState.Succeeded ? job.Output : null)));
                }
            }
            return ValueTask.FromResult<IReadOnlyList<RunMember>>(members);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.MemberIds(jobIds, _bounds);
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<MemberRead>>([
                .. ids.Select(id => _jobs.GetValueOrDefault(id))
                    .Where(job => job is { WorkflowId: not null })
                    .Select(job => new MemberRead(job! with { Tags = JobTags.Empty, Output = null }, job!.State == JobState.Succeeded ? job.Output : null)),
            ]);
        }
    }

    /// <inheritdoc/>
    public ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.MarkIds(runIds, _bounds);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (_runSummaries.TryGetValue(id, out var row))
                {
                    _runSummaries[id] = row with { DirtyVersion = row.DirtyVersion + 1 };
                }
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
    {
        var ids = RunSummaryArguments.MarkIds(runIds, _bounds);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (_runSummaries.TryGetValue(id, out var row) && row is { Summary.EndedAt: null, IsDirty: false })
                {
                    _runSummaries[id] = row with { StaleFrom = DateTimeOffset.MinValue };
                }
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_runSummaries.TryGetValue(runId, out var row))
            {
                return ValueTask.FromResult(false);
            }
            if (!_runIndex.ContainsKey((RunAttribute.RunKey, runId.ToString("D"))))
            {
                _runSummaries.Remove(runId);
                return ValueTask.FromResult(true);
            }
            _runSummaries[runId] = row with { RefreshedAt = now };
            return ValueTask.FromResult(false);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
        DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = RunSummaryArguments.PageSize(query.Limit, _bounds);
        lock (_gate)
        {
            var claimed = DirtyRunSummariesLocked(query, limit);
            foreach (var row in claimed)
            {
                var held = _runSummaries[row.RunId];
                _runSummaries[row.RunId] = held with { RefreshedAt = now, StaleFrom = held.IsDirty ? held.StaleFrom : now };
            }
            return ValueTask.FromResult(claimed);
        }
    }

    internal IReadOnlyList<DirtyRunSummary> PeekDirtyRunSummaries(DirtyRunSummaryQuery query)
    {
        lock (_gate)
        {
            return DirtyRunSummariesLocked(query, RunSummaryArguments.PageSize(query.Limit, _bounds));
        }
    }

    private IReadOnlyList<DirtyRunSummary> DirtyRunSummariesLocked(DirtyRunSummaryQuery query, int limit)
    {
        var agents = query.Agents?.ToHashSet(StringComparer.Ordinal);
        return [
            .. _runSummaries.Values
                .Where(row => (row.IsDirtyBefore(query.RefreshedBefore) || row.IsStale(query.StaleBefore))
                    && (agents is null || agents.Contains(row.Summary.Agent)))
                .OrderBy(row => row.IsDirty ? 0 : 1)
                .ThenBy(row => row.IsDirty ? row.RefreshedAt : row.StaleFrom)
                .ThenBy(row => row.Summary.RunId)
                .Take(limit)
                .Select(row => new DirtyRunSummary(row.Summary.RunId, row.Summary.Agent, row.DirtyVersion, row.WalkFrom)),
        ];
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = RunSummaryArguments.PageSize(query.Limit, _bounds);
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<RunSummaryRow>>([
                .. _runSummaries.Values
                    .Where(row => (query.After is not { } after || IsAfter(row.Summary, after)) && MatchesLocked(row.Summary, query.Filter))
                    .OrderByDescending(row => row.Summary.StartedAt)
                    .ThenByDescending(row => row.Summary.RunId)
                    .Take(limit)
                    .Select(row => new RunSummaryRow(row.Summary, row.RefreshedAt)),
            ]);
        }
    }

    /// <inheritdoc/>
    public ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate)
        {
            long count = 0;
            foreach (var row in _runSummaries.Values)
            {
                if (MatchesLocked(row.Summary, filter) && ++count == limit)
                {
                    break;
                }
            }
            return ValueTask.FromResult(count);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
        RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<RunSummaryGroupCount>>([
                .. _runSummaries.Values
                    .Where(row => MatchesLocked(row.Summary, filter))
                    .Take((int)Math.Min(limit, int.MaxValue))
                    .GroupBy(row => (row.Summary.Status, row.Summary.WaitReason, row.Summary.Attention))
                    .Select(group => new RunSummaryGroupCount(group.Key.Status, group.Key.WaitReason, group.Key.Attention, group.LongCount())),
            ]);
        }
    }

    private void StartRunSummaryLocked(RunSummaryValues? summary, DateTimeOffset now)
    {
        if (summary is not null)
        {
            _runSummaries[summary.RunId] = new SummaryRow(summary, DirtyVersion: 1, CleanVersion: 0, RefreshedAt: now, StaleFrom: null, WalkFrom: null);
        }
    }

    private void RemoveRunSummariesLocked(IEnumerable<RunAttribute> releasedIndexRows)
    {
        foreach (var row in releasedIndexRows)
        {
            if (row.Key == RunAttribute.RunKey && Guid.TryParseExact(row.Value, "D", out var runId) && row.Value == runId.ToString("D"))
            {
                _runSummaries.Remove(runId);
            }
        }
    }

    private static bool IsAfter(RunSummaryValues summary, RunSummaryCursor cursor)
        => summary.StartedAt < cursor.StartedAt || (summary.StartedAt == cursor.StartedAt && summary.RunId.CompareTo(cursor.RunId) < 0);

    private bool MatchesLocked(RunSummaryValues summary, RunSummaryFilter filter)
        => (filter.Agent is null || string.Equals(summary.Agent, filter.Agent, StringComparison.Ordinal))
        && (filter.Status is null || summary.Status == filter.Status)
        && (filter.WaitReason is null || summary.WaitReason == filter.WaitReason)
        && (!filter.Attention || summary.Attention)
        && (filter.ParentRunId is null || summary.ParentRunId == filter.ParentRunId)
        && (filter.Attributes.Count == 0
            || (_runAttributes.TryGetValue(summary.Segment, out var rows) && filter.Attributes.All(rows.Contains)));

    private readonly record struct SummaryRow(
        RunSummaryValues Summary, long DirtyVersion, long CleanVersion, DateTimeOffset RefreshedAt, DateTimeOffset? StaleFrom, Guid? WalkFrom)
    {
        public bool IsDirty => DirtyVersion > CleanVersion;

        public bool IsDirtyBefore(DateTimeOffset refreshedBefore) => IsDirty && RefreshedAt < refreshedBefore;

        public bool IsStale(DateTimeOffset staleBefore)
            => Summary.EndedAt is null && DirtyVersion == CleanVersion && StaleFrom < staleBefore;

        public bool AcceptsWriteAt(long version) => (DirtyVersion == version || CleanVersion < version) && version <= DirtyVersion;
    }
}
