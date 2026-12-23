using System.Collections.Concurrent;
using BackWave.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

internal sealed class AgentRunMarks
{
    public const int Capacity = 100_000;

    private readonly ConcurrentDictionary<Guid, byte> _runs = new();
    private int _count;

    public void MarkIfRoom(Guid runId)
    {
        if (Volatile.Read(ref _count) < Capacity && _runs.TryAdd(runId, 0))
        {
            Interlocked.Increment(ref _count);
        }
    }

    public async ValueTask FlushAsync(IJobStore store, CancellationToken cancellationToken)
    {
        var taken = new List<Guid>();
        foreach (var runId in _runs.Keys)
        {
            if (_runs.TryRemove(runId, out _))
            {
                Interlocked.Decrement(ref _count);
                taken.Add(runId);
            }
        }
        var page = store.Bounds.MaxMonitorPageSize;
        for (var from = 0; from < taken.Count; from += page)
        {
            try
            {
                await ((IAgentRunSummaryStore)store).MarkRunsDirtyAsync(taken.GetRange(from, Math.Min(page, taken.Count - from)), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                foreach (var runId in taken.Skip(from))
                {
                    MarkIfRoom(runId);
                }
                throw;
            }
        }
    }
}

internal sealed class AgentRunSummaryRefresher(IJobStore store, AgentCatalog catalog, TimeProvider clock, ILogger logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    // A refresh on any host restarts the interval for its run, so the interval bounds the reads of one busy run
    // across the fleet, not per host. On the pass grid a busy run is read every second pass.
    public static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    public const int PageSize = 25;

    public const int PagesPerPass = 20;

    private const int MaxLoggedFailures = 10_000;

    private static readonly ILookup<Guid, RunMember> NoMembers = Array.Empty<RunMember>().ToLookup(member => member.RunId);

    private readonly SettledSlots _settled = new();
    private readonly HashSet<Guid> _loggedFailures = [];
    private readonly IAgentRunSummaryStore _summaries
        = AgentCatalog.HasCapabilities(store) ? (IAgentRunSummaryStore)store : throw AgentCatalog.MissingCapability(store);
    private Dictionary<Guid, ControlRow>? _holdingControls;

    public async ValueTask PassAsync(CancellationToken cancellationToken)
    {
        await catalog.Marks.FlushAsync(store, cancellationToken).ConfigureAwait(false);
        var controls = await AgentControlSnapshot.For((IAgentControlStore)store).ReadAsync(clock, fresh: true, cancellationToken).ConfigureAwait(false);
        await MarkHoldChangesAsync(controls.Active, cancellationToken).ConfigureAwait(false);
        var agents = catalog.AgentNames.ToList();
        var tried = new HashSet<Guid>();
        var pageSize = Math.Min(PageSize, store.Bounds.MaxMonitorPageSize);
        for (var page = 0; page < PagesPerPass; page++)
        {
            var now = clock.GetUtcNow();
            var rows = await _summaries.ClaimDirtyRunSummariesAsync(
                new DirtyRunSummaryQuery { Agents = agents, RefreshedBefore = now - MinRefreshInterval, StaleBefore = now - StaleAfter, Limit = pageSize },
                now, cancellationToken).ConfigureAwait(false);
            var untried = rows.Where(row => tried.Add(row.RunId)).ToList();
            var members = await ReadMembersAsync(untried, cancellationToken).ConfigureAwait(false);
            foreach (var row in untried)
            {
                await RefreshOrSetAsideAsync(row, members, controls.Active, now, cancellationToken).ConfigureAwait(false);
            }
            if (rows.Count == 0 || untried.Count == 0)
            {
                return;
            }
        }
    }

    public ValueTask FlushMarksAsync(CancellationToken cancellationToken) => catalog.Marks.FlushAsync(store, cancellationToken);

    private async ValueTask<ILookup<Guid, RunMember>> ReadMembersAsync(IReadOnlyList<DirtyRunSummary> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return NoMembers;
        }
        try
        {
            return (await _summaries.ReadRunMembersAsync([.. rows.Select(row => row.RunId)], cancellationToken).ConfigureAwait(false))
                .ToLookup(member => member.RunId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            foreach (var row in rows)
            {
                LogRefreshFailedOncePerRun(exception, row.RunId);
            }
            return NoMembers;
        }
    }

    // A row left at the head of the dirty list would come back first on every page of every pass, so a row this
    // pass cannot refresh goes behind the others, or goes away with its run.
    private async ValueTask RefreshOrSetAsideAsync(
        DirtyRunSummary row, ILookup<Guid, RunMember> members, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await RefreshAsync(row, [.. members[row.RunId]], active, readAt, cancellationToken).ConfigureAwait(false))
            {
                _loggedFailures.Remove(row.RunId);
                return;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRefreshFailedOncePerRun(exception, row.RunId);
        }
        try
        {
            await _summaries.SetAsideRunSummaryAsync(row.RunId, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRefreshFailedOncePerRun(exception, row.RunId);
        }
    }

    private void LogRefreshFailedOncePerRun(Exception exception, Guid runId)
    {
        if (_loggedFailures.Count == MaxLoggedFailures)
        {
            _loggedFailures.Clear();
        }
        if (_loggedFailures.Add(runId))
        {
            AgentLog.RunSummaryRefreshFailed(logger, exception, runId);
        }
    }

    private async ValueTask<bool> RefreshAsync(
        DirtyRunSummary row, IReadOnlyList<RunMember> members, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt,
        CancellationToken cancellationToken)
    {
        if (await RunSegments.FromMembersAsync(store, row.RunId, members, _settled, cancellationToken).ConfigureAwait(false) is not { } run
            || catalog.FindOrDefault(run.Seed.Definition) is not { } agent)
        {
            _settled.Forget(row.RunId);
            return false;
        }
        var projection = AgentRuns.Project(run.Seed, agent.Definition.StartNode, run.RootId, run.Slots, readAt, active);
        if (projection.EndedAt is not null)
        {
            _settled.Forget(row.RunId);
        }
        await _summaries.WriteRunSummaryAsync(
                AgentRunSummaries.Of(run.Seed, run.Current, projection), row.Version, AgentRunSummaries.DueAt(run, projection), readAt, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private async ValueTask MarkHoldChangesAsync(IReadOnlyList<ControlRow> active, CancellationToken cancellationToken)
    {
        var holding = active.Where(row => row.Verb is ControlVerb.Disable or ControlVerb.Quarantine).ToDictionary(row => row.ControlId);
        var mark = _holdingControls is null ? Mark.MayHaveChanged : Mark.Changed;
        if (_holdingControls is not { } before)
        {
            await MarkEveryRunListedHeldAsync(mark, cancellationToken).ConfigureAwait(false);
            before = [];
        }
        List<ControlRow> changed =
        [
            .. holding.Values.Where(row => !before.ContainsKey(row.ControlId)),
            .. before.Values.Where(row => !holding.ContainsKey(row.ControlId)),
        ];
        foreach (var control in changed)
        {
            await MarkHeldScopeAsync(control, mark, cancellationToken).ConfigureAwait(false);
        }
        if (changed.Any(control => AgentControlScope.Of(control).IndexRow?.Key is ReservedKeys.Definition or ReservedKeys.Deployment))
        {
            await MarkEveryWaitingChildRunAsync(mark, cancellationToken).ConfigureAwait(false);
        }
        _holdingControls = holding;
    }

    private async ValueTask MarkEveryRunListedHeldAsync(Mark mark, CancellationToken cancellationToken)
    {
        foreach (var held in new[] { AgentWaitReason.Paused, AgentWaitReason.Quarantined })
        {
            await MarkListedAsync(new RunSummaryFilter { Status = (int)AgentRunStatus.Waiting, WaitReason = (int)held }, _ => true, mark, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask MarkHeldScopeAsync(ControlRow control, Mark mark, CancellationToken cancellationToken)
    {
        if (AgentControlScope.Of(control).IndexRow is not { } indexRow)
        {
            await MarkExecutionScopeAsync(control, mark, cancellationToken).ConfigureAwait(false);
            return;
        }
        await MarkWaitingAsync(indexRow, mark, cancellationToken).ConfigureAwait(false);
        if (indexRow.Key == ReservedKeys.Run)
        {
            await MarkWaitingDescendantsAsync(indexRow.Value, mark, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask MarkExecutionScopeAsync(ControlRow control, Mark mark, CancellationToken cancellationToken)
    {
        if (control.ChildRunId is { } child)
        {
            await MarkWaitingDescendantsAsync(child.ToString("D"), mark, cancellationToken).ConfigureAwait(false);
        }
        Guid[] runs = [.. new[] { control.RunId, control.ChildRunId }.OfType<Guid>()];
        await MarkAsync(runs, mark, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask MarkEveryWaitingChildRunAsync(Mark mark, CancellationToken cancellationToken)
        => MarkListedAsync(new RunSummaryFilter { Status = (int)AgentRunStatus.Waiting }, row => row.ParentRunId is not null, mark, cancellationToken);

    private ValueTask MarkWaitingDescendantsAsync(string runId, Mark mark, CancellationToken cancellationToken)
        => MarkWaitingAsync(new RunAttribute(ReservedKeys.Ancestor, runId), mark, cancellationToken);

    private ValueTask MarkWaitingAsync(RunAttribute scope, Mark mark, CancellationToken cancellationToken)
        => MarkListedAsync(new RunSummaryFilter { Status = (int)AgentRunStatus.Waiting, Attributes = [scope] }, _ => true, mark, cancellationToken);

    private async ValueTask MarkListedAsync(
        RunSummaryFilter filter, Func<RunSummaryValues, bool> marked, Mark mark, CancellationToken cancellationToken)
    {
        RunSummaryCursor? after = null;
        var limit = store.Bounds.MaxMonitorPageSize;
        while (true)
        {
            var page = await _summaries.ListRunSummariesAsync(new RunSummaryQuery { Filter = filter, After = after, Limit = limit }, cancellationToken)
                .ConfigureAwait(false);
            if (page.Count == 0)
            {
                return;
            }
            await MarkAsync([.. page.Select(row => row.Summary).Where(marked).Select(summary => summary.RunId)], mark, cancellationToken)
                .ConfigureAwait(false);
            if (page.Count < limit)
            {
                return;
            }
            after = new RunSummaryCursor(page[^1].Summary.StartedAt, page[^1].Summary.RunId);
        }
    }

    private ValueTask MarkAsync(IReadOnlyCollection<Guid> runIds, Mark mark, CancellationToken cancellationToken)
        => mark == Mark.Changed
            ? _summaries.MarkRunsDirtyAsync(runIds, cancellationToken)
            : _summaries.MarkRunsStaleAsync(runIds, cancellationToken);

    private enum Mark
    {
        Changed,
        MayHaveChanged,
    }
}

internal sealed class AgentRunSummaryService(AgentRunSummaryRefresher refresher, ILogger logger)
    : BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan StopFlushTimeout = TimeSpan.FromSeconds(5);

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // The host stops its services one by one, and the worker groups write their last outcomes as they stop, which
    // can be after this loop ended. Once every service has stopped, the marks of those outcomes go to the store.
    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StopFlushTimeout);
        try
        {
            await refresher.FlushMarksAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AgentLog.RunMarksAtStopNotWritten(logger, exception);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(AgentRunSummaryRefresher.Interval);
        try
        {
            do
            {
                try
                {
                    await refresher.PassAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    AgentLog.RunSummaryPassFailed(logger, exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Runs to completion, so a host that disposes without a stop does not log it as a failure.
        }
    }
}
