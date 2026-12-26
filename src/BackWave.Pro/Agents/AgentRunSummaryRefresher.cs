using System.Collections.Concurrent;
using System.Text.Json;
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

    public const int MaxReadRounds = 32;

    private const int MaxLoggedFailures = 10_000;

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
            await RefreshPageAsync(untried, controls.Active, now, cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0 || untried.Count == 0)
            {
                return;
            }
        }
    }

    public ValueTask FlushMarksAsync(CancellationToken cancellationToken) => catalog.Marks.FlushAsync(store, cancellationToken);

    private async ValueTask RefreshPageAsync(
        IReadOnlyList<DirtyRunSummary> rows, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }
        var walks = await ReadPageAsync(rows, active, readAt, cancellationToken).ConfigureAwait(false);
        await WriteAsync(walks, readAt, cancellationToken).ConfigureAwait(false);
        foreach (var walk in walks.Where(walk => walk.Outcome is WalkOutcome.RetryAlone))
        {
            await RefreshPageAsync([walk.Row], active, readAt, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<IReadOnlyList<RunWalk>> ReadPageAsync(
        IReadOnlyList<DirtyRunSummary> rows, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        var walks = rows.Select(row => new RunWalk(row)).ToList();
        var fromStarts = new List<(RunWalk Walk, Guid Start)>();
        foreach (var walk in walks)
        {
            if (walk.Row.WalkFrom is { } start)
            {
                fromStarts.Add((walk, start));
            }
        }
        await ReadFromWalkStartsAsync(fromStarts, active, readAt, cancellationToken).ConfigureAwait(false);
        await ReadInFullAsync([.. walks.Where(walk => walk.Outcome is WalkOutcome.NeedsFullRead)], active, readAt, cancellationToken).ConfigureAwait(false);
        return walks;
    }

    private async ValueTask ReadFromWalkStartsAsync(
        IReadOnlyList<(RunWalk Walk, Guid Start)> walks, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt,
        CancellationToken cancellationToken)
    {
        foreach (var (walk, start) in walks)
        {
            walk.WantChainFrom(start, maxSuccessors: SuccessorsToPrefetch(round: 0));
        }
        for (var round = 0; walks.Any(read => read.Walk.Outcome is WalkOutcome.Reading); round++)
        {
            var reading = walks.Where(read => read.Walk.Outcome is WalkOutcome.Reading).ToList();
            if (round == MaxReadRounds)
            {
                reading.ForEach(read => read.Walk.Outcome = WalkOutcome.NeedsFullRead);
                return;
            }
            try
            {
                await ReadWantedAsync([.. reading.Select(read => read.Walk)], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                FailTogether([.. reading.Select(read => read.Walk)], exception);
                return;
            }
            foreach (var (walk, start) in reading.Where(read => read.Walk.Outcome is WalkOutcome.Reading))
            {
                if (walk.ById.Find(start) is not { } startSlot)
                {
                    walk.Outcome = WalkOutcome.NeedsFullRead;
                    continue;
                }
                try
                {
                    walk.Seed ??= JsonSerializer.Deserialize(AgentSlot.RawSeed(startSlot.Job.Payload), AgentJson.Default.AgentSeed)!;
                    if (walk.Seed.RunId != walk.Row.RunId)
                    {
                        walk.Outcome = WalkOutcome.NeedsFullRead;
                        continue;
                    }
                    Walk(walk, walk.Seed, walk.ById, start, active, readAt);
                }
                catch (Exception exception)
                {
                    walk.Fail(exception);
                    continue;
                }
                if (walk.Outcome is WalkOutcome.Reading)
                {
                    foreach (var id in walk.ById.Missed)
                    {
                        walk.WantChainFrom(id, maxSuccessors: SuccessorsToPrefetch(round + 1));
                    }
                }
            }
        }
    }

    private static int SuccessorsToPrefetch(int round) => 2 << Math.Min(round, 7);

    private static void FailTogether(IReadOnlyList<RunWalk> walks, Exception exception)
    {
        foreach (var walk in walks)
        {
            if (walks.Count == 1)
            {
                walk.Fail(exception);
            }
            else
            {
                walk.Outcome = WalkOutcome.RetryAlone;
            }
        }
    }

    private async ValueTask ReadWantedAsync(IReadOnlyList<RunWalk> walks, CancellationToken cancellationToken)
    {
        var wanted = walks.SelectMany(walk => walk.TakeWanted().Select(id => (id, walk))).ToLookup(pair => pair.id, pair => pair.walk);
        var ids = wanted.Select(group => group.Key).ToList();
        var read = new Dictionary<Guid, MemberRead>();
        for (var from = 0; from < ids.Count; from += store.Bounds.MaxMonitorPageSize)
        {
            foreach (var member in await _summaries.ReadMembersAsync(
                         ids.GetRange(from, Math.Min(store.Bounds.MaxMonitorPageSize, ids.Count - from)), cancellationToken).ConfigureAwait(false))
            {
                read[member.Job.JobId] = member;
            }
        }
        foreach (var group in wanted)
        {
            foreach (var walk in group.Where(walk => walk.Outcome is WalkOutcome.Reading))
            {
                try
                {
                    if (read.TryGetValue(group.Key, out var member) && member.Job.WireName == AgentSlot.WireName)
                    {
                        walk.ById.Add(await RunSegments.SlotOfAsync(store, member, cancellationToken).ConfigureAwait(false));
                    }
                    else
                    {
                        walk.ById.Absent(group.Key);
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    walk.Fail(exception);
                }
            }
        }
    }

    private async ValueTask ReadInFullAsync(
        IReadOnlyList<RunWalk> walks, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        if (walks.Count == 0)
        {
            return;
        }
        ILookup<Guid, RunMember> members;
        try
        {
            members = (await _summaries.ReadRunMembersAsync([.. walks.Select(walk => walk.Row.RunId)], cancellationToken).ConfigureAwait(false))
                .ToLookup(member => member.RunId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            FailTogether(walks, exception);
            return;
        }
        foreach (var walk in walks)
        {
            try
            {
                if (await RunSegments.FromMembersAsync(store, walk.Row.RunId, [.. members[walk.Row.RunId]], cancellationToken).ConfigureAwait(false)
                    is not { } run)
                {
                    walk.Outcome = WalkOutcome.Unreadable;
                    continue;
                }
                Walk(walk, run.Seed, new WholeRunSlots(run.Slots), run.RootId, active, readAt);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                walk.Fail(exception);
            }
        }
    }

    private void Walk(RunWalk walk, AgentSeed seed, RunSlotView view, Guid from, IReadOnlyCollection<ControlRow> active, DateTimeOffset readAt)
    {
        if (catalog.FindOrDefault(seed.Definition) is not { } agent)
        {
            walk.Outcome = WalkOutcome.Unreadable;
            return;
        }
        view.BeginWalk();
        RunProjection projection;
        try
        {
            projection = AgentRuns.Project(seed, agent.Definition.StartNode, from, view, readAt, active);
        }
        catch (Exception) when (view.Missed.Count > 0)
        {
            return;
        }
        catch (Exception) when (view.LookedUpAnAbsentSlot)
        {
            walk.Outcome = WalkOutcome.NeedsFullRead;
            return;
        }
        var hold = projection.BudgetHeldAt is { } held
            ? BudgetRules.HoldOf(catalog, seed, held, held.Continued is null && held.Payload.Parent is { } parentId && view.TryGetValue(parentId, out var parent) ? parent : null)
            : null;
        if (view.Missed.Count > 0)
        {
            return;
        }
        if (view.NeedsAFullRead(projection))
        {
            walk.Outcome = WalkOutcome.NeedsFullRead;
            return;
        }
        var summary = AgentRunSummaries.Of(seed, projection.Tip.WorkflowId!.Value, projection, hold);
        // A scope attribute value may be longer than a store's governance text bound: the row then names no budget
        // rather than failing its refresh.
        if (summary.BudgetHold is { } named && !AgentRunSummaries.Fits(named, store.Bounds))
        {
            summary = summary with { BudgetHold = null };
        }
        var write = new RunSummaryWrite(
            summary, walk.Row.Version,
            AgentRunSummaries.DueAt(view.Touched, projection), projection.ResumeAt);
        write.Summary.Validate(store.Bounds);
        walk.Read(projection, write);
    }

    private async ValueTask WriteAsync(IReadOnlyList<RunWalk> walks, DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        var read = walks.Where(walk => walk.Outcome is WalkOutcome.Read).ToList();
        if (read.Count > 0)
        {
            try
            {
                await _summaries.WriteRunSummariesAsync([.. read.Select(walk => walk.Write).OfType<RunSummaryWrite>()], readAt, cancellationToken).ConfigureAwait(false);
                read.ForEach(walk => _loggedFailures.Remove(walk.Row.RunId));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                FailTogether(read, exception);
            }
        }
        await SetAsideAsync([.. walks.Where(walk => walk.Outcome is WalkOutcome.Failed or WalkOutcome.Unreadable)], cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SetAsideAsync(IReadOnlyList<RunWalk> walks, CancellationToken cancellationToken)
    {
        foreach (var walk in walks)
        {
            if (walk.Failure is { } failure)
            {
                LogRefreshFailedOncePerRun(failure, walk.Row.RunId);
            }
            try
            {
                await _summaries.SetAsideRunSummaryAsync(walk.Row.RunId, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogRefreshFailedOncePerRun(exception, walk.Row.RunId);
            }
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
        await MarkListedAsync(
                new RunSummaryFilter { Status = (int)AgentRunStatus.Waiting, WaitReason = (int)AgentWaitReason.BudgetExhausted },
                row => row.BudgetHold is not { } hold || hold.Since != row.WaitingSince,
                mark, cancellationToken)
            .ConfigureAwait(false);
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

internal sealed class RunWalk(DirtyRunSummary row)
{
    private readonly HashSet<Guid> _wanted = [];

    public DirtyRunSummary Row { get; } = row;

    public SlotsReadById ById { get; } = new();

    public AgentSeed? Seed { get; set; }

    public WalkOutcome Outcome { get; set; } = row.WalkFrom is null ? WalkOutcome.NeedsFullRead : WalkOutcome.Reading;

    public RunSummaryWrite? Write { get; private set; }

    public RunProjection? Projection { get; private set; }

    public Exception? Failure { get; private set; }

    public void WantChainFrom(Guid id, int maxSuccessors)
    {
        if (!ById.Knows(id))
        {
            _wanted.Add(id);
        }
        for (var (next, left) = (AgentRuns.NextOf(id, null), maxSuccessors); left > 0 && !ById.Knows(next); (next, left) = (AgentRuns.NextOf(next, null), left - 1))
        {
            _wanted.Add(next);
        }
    }

    public IReadOnlyCollection<Guid> TakeWanted()
    {
        Guid[] wanted = [.. _wanted];
        _wanted.Clear();
        return wanted;
    }

    public void Read(RunProjection projection, RunSummaryWrite write) => (Projection, Write, Outcome) = (projection, write, WalkOutcome.Read);

    public void Fail(Exception exception) => (Failure, Outcome) = (exception, WalkOutcome.Failed);
}

internal enum WalkOutcome
{
    Reading,
    NeedsFullRead,
    Read,
    Unreadable,
    Failed,
    RetryAlone,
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
