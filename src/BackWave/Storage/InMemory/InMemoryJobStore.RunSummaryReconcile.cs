namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore
{
    /// <inheritdoc/>
    public ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
        int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate)
        {
            var gone = _runSummaries.Keys.Where(runId => !_runIndex.ContainsKey((RunAttribute.RunKey, runId.ToString("D")))).Take(limit).ToList();
            foreach (var runId in gone)
            {
                _runSummaries.Remove(runId);
            }
            var added = 0;
            foreach (var ((key, value), workflows) in _runIndex)
            {
                if (added == limit)
                {
                    break;
                }
                if (key != RunAttribute.RunKey || !Guid.TryParseExact(value, "D", out var runId) || runId.ToString("D") != value
                    || _runSummaries.ContainsKey(runId)
                    || workflows.Select(id => _workflows[id]).Where(workflow => !string.IsNullOrEmpty(workflow.Name))
                        .OrderByDescending(workflow => workflow.CreatedAt).ThenByDescending(workflow => workflow.WorkflowId)
                        .FirstOrDefault() is not { } newest)
                {
                    continue;
                }
                var placeholder = new RunSummaryValues
                {
                    RunId = runId, Segment = newest.WorkflowId, Agent = newest.Name!, Version = 0, Status = 0, StartedAt = newest.CreatedAt,
                };
                _runSummaries[runId] = new SummaryRow(placeholder, DirtyVersion: 1, CleanVersion: 0, RefreshedAt: DateTimeOffset.MinValue, StaleFrom: null, WalkFrom: null);
                added++;
            }
            var changed = _runSummaries
                .Where(entry => entry.Value is { Summary.EndedAt: null, IsDirty: false } row
                    && _jobs.Values.Any(job => job.WorkflowId == row.Summary.Segment && job.TerminalAt > row.RefreshedAt && job.TerminalAt < endedBefore))
                .Select(entry => entry.Key).Take(limit).ToList();
            foreach (var runId in changed)
            {
                var row = _runSummaries[runId];
                _runSummaries[runId] = row with { DirtyVersion = row.DirtyVersion + 1 };
            }
            return ValueTask.FromResult(new RunSummaryReconcileResult(gone.Count, added, changed.Count));
        }
    }
}
