using BackWave.Dashboard;
using BackWave.Monitor;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

internal static class AgentRunsLoader
{
    private const int PageSize = 50;

    public static async Task<Dictionary<string, object?>?> LoadAsync(DashboardPageContext context)
        => await ModelAsync(context).ConfigureAwait(false) is { } model
            ? new Dictionary<string, object?> { ["Model"] = model }
            : null;

    public static async Task<AgentRunsPageModel?> ModelAsync(DashboardPageContext context)
    {
        var http = context.Http;
        var services = http.RequestServices;
        var agents = services.GetRequiredService<BackWaveAgentsDashboardOptions>();
        if (await agents.AuthorizeViewAgents(http).ConfigureAwait(false) is not { } access
            || services.GetService<AgentMonitor>() is not { } monitor
            || services.GetService<AgentOperator>() is not { } @operator)
        {
            return null;
        }
        var ct = http.RequestAborted;
        var request = http.Request.Query;
        var query = AgentRunsQuery.Parse(key => request[key] is [{ } value] ? value : null);
        var scope = RunsScope.Of(query.Agent, query.Attr, access.Filter);
        var tab = AgentRunsTabs.Of(query.Tab).Filter;
        var asked = scope is RunsScope.Listed listed ? listed.Filter(tab) : tab with { Attributes = access.Filter };
        var (gate, set, allows) = await @operator.AskAsync(new AgentOperatorRequest.ListRuns(asked), ct).ConfigureAwait(false);
        if (!allows)
        {
            return new AgentRunsPageModel.Denied(context.BasePath, gate, !set);
        }

        AgentRunCounts? counts;
        AgentRunPage page;
        try
        {
            (counts, page) = scope switch
            {
                RunsScope.Listed shown => (
                    await CountAsync(monitor, shown.Filter(new AgentRunFilter()), ct).ConfigureAwait(false),
                    await monitor.ListRunsAsync(
                        new AgentRunListQuery
                        {
                            Filter = shown.Filter(tab),
                            After = query.After,
                            Limit = Math.Min(PageSize, services.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize),
                        },
                        ct).ConfigureAwait(false)),
                RunsScope.Outside => (AgentRunsCounts.Zero, new AgentRunPage([], null)),
                _ => (null, new AgentRunPage([], null)),
            };
        }
        catch (UnauthorizedAccessException)
        {
            return new AgentRunsPageModel.Denied(context.BasePath, gate, Unset: false);
        }

        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var catalog = services.GetRequiredService<AgentCatalog>();
        var spends = await SpendsAsync(services, catalog, monitor, @operator, page.Runs, ct).ConfigureAwait(false);
        var buttons = new AgentRunButtons(http, agents, @operator, context.Options.ResolveActor(http), $"{context.BasePath}/agents");
        var model = new AgentRunsPageModel.Shown(context.BasePath)
        {
            Now = now,
            Query = query,
            Scope = scope,
            Notice = AgentRunNotices.Parse(request["notice"] is [{ } code] ? code : null),
            Counts = counts,
            Rows = [.. page.Runs.Select(run => AgentRunsRows.Row(run, spends[run.RunId], now))],
            Next = page.Next,
            Agents = [.. catalog.AgentNames.Append(query.Agent).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Controls = await ControlsAsync(monitor, @operator, buttons, AgentViewReach.Of(access), gate, ct).ConfigureAwait(false),
        };
        if (!buttons.AnyLive)
        {
            return model;
        }
        return AgentFormTokens.Of(context) is var (field, token)
            ? model with { AntiforgeryField = field, AntiforgeryToken = token }
            : model with { FormsLocked = "Reload the page to act on a control." };
    }

    private static async Task<AgentRunCounts> CountAsync(AgentMonitor monitor, AgentRunFilter filter, CancellationToken ct)
    {
        var counts = await monitor.CountRunsByStatusAsync(filter, ct).ConfigureAwait(false);
        if (!AgentRunsCounts.IsCut(counts))
        {
            return counts;
        }
        var needs = await monitor.CountRunsByStatusAsync(filter with { NeedsAttention = true }, ct).ConfigureAwait(false);
        if (!AgentRunsCounts.IsCut(needs))
        {
            return AgentRunsCounts.WithExact(counts, needs);
        }
        var attention = await monitor.CountRunsAsync(filter with { NeedsAttention = true }, ct).ConfigureAwait(false);
        var failed = await monitor.CountRunsAsync(filter with { Status = AgentRunStatus.Failed }, ct).ConfigureAwait(false);
        var waits = new Dictionary<AgentWaitReason, AgentRunCount>();
        foreach (var reason in AgentRunsCounts.ActedOn)
        {
            waits[reason] = await monitor.CountRunsAsync(filter with { WaitReason = reason }, ct).ConfigureAwait(false);
        }
        return AgentRunsCounts.WithExact(counts, attention, failed, waits);
    }

    private static async Task<Dictionary<Guid, RunSpend>> SpendsAsync(
        IServiceProvider services, AgentCatalog catalog, AgentMonitor monitor, AgentOperator @operator, IReadOnlyList<AgentRunSummary> runs, CancellationToken ct)
    {
        var spends = new Dictionary<Guid, RunSpend>();
        var keys = new Dictionary<string, (Guid RunId, string Unit)>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var (gate, set, allows) = await @operator.AskAsync(new AgentOperatorRequest.ViewBudgets(run.RunId), ct).ConfigureAwait(false);
            if (!allows)
            {
                spends[run.RunId] = new RunSpend.Denied(set ? $"{gate} denies you this run's budgets." : $"{gate} is not set on this host, so it denies this run's budgets.");
                continue;
            }
            spends[run.RunId] = RunSpend.None;
            var own = catalog.FindOrDefault(run.Agent)?.RunBudgets.Select(b => b.Unit) ?? [];
            foreach (var unit in catalog.Governance.Units.Concat(own).Distinct(StringComparer.Ordinal))
            {
                keys[BudgetRules.RunKey(run.RunId, unit)] = (run.RunId, unit);
            }
        }
        if (keys.Count == 0)
        {
            return spends;
        }
        var rows = await ((IBudgetStore)services.GetRequiredService<IJobStore>()).GetBudgetsAsync(keys.Keys, ct).ConfigureAwait(false);
        foreach (var byRun in rows.Where(r => keys.ContainsKey(r.BudgetKey)).GroupBy(r => keys[r.BudgetKey].RunId))
        {
            var held = runs.First(run => run.RunId == byRun.Key).Wait?.Reason == AgentWaitReason.BudgetExhausted && byRun.Any(CanHold)
                ? await BudgetHoldAsync(monitor, byRun.Key, ct).ConfigureAwait(false)
                : null;
            spends[byRun.Key] = AgentRunsRows.Spend(byRun.Key, held, byRun.Select(row => new AgentBudgetView
            {
                Scope = AgentBudgetScope.Run(byRun.Key),
                Unit = row.Unit,
                Mode = row.Mode,
                Limit = row.Limit,
                Consumed = row.Consumed,
                Reserved = row.Reserved,
            }));
        }
        return spends;
    }

    private static bool CanHold(BudgetRow row) => row.Mode == BudgetMode.Hard || row.Consumed >= row.Limit;

    private static async Task<BudgetHold?> BudgetHoldAsync(AgentMonitor monitor, Guid runId, CancellationToken ct)
    {
        try
        {
            return await monitor.ReadRunAsync(runId, ct).ConfigureAwait(false) is AgentRunRead.Projected read ? monitor.BudgetHoldOf(read) : null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<ControlsCard> ControlsAsync(
        AgentMonitor monitor, AgentOperator @operator, AgentRunButtons buttons, AgentViewReach reach, string runsGate, CancellationToken ct)
    {
        var (gate, set, allows) = await @operator.AskAsync(new AgentOperatorRequest.List(), ct).ConfigureAwait(false);
        if (!allows)
        {
            return ControlsCard.Denied(gate, !set);
        }
        IReadOnlyList<AgentControl> controls;
        try
        {
            controls = await @operator.ListControlsAsync(ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return ControlsCard.Denied(gate, unset: false);
        }
        var pick = ControlsPick.Of(controls, reach);
        var lines = new List<ControlLine>();
        foreach (var control in pick.Listed)
        {
            var (held, denied) = AgentRunsRows.HeldBy(control) is { } filter ? await HeldAsync(monitor, filter, runsGate, ct).ConfigureAwait(false) : (null, null);
            var button = await buttons.EndListedControlAsync("ag-dlg-ctl", control, ct).ConfigureAwait(false);
            lines.Add(new ControlLine(control, held, denied, button));
        }
        return new ControlsCard(gate, Unset: false, Shown: true, lines, pick.More, pick.Hidden);
    }

    private static async Task<(string? Held, string? Denied)> HeldAsync(AgentMonitor monitor, AgentRunFilter filter, string runsGate, CancellationToken ct)
    {
        try
        {
            return (AgentRunsCounts.Text(await monitor.CountRunsAsync(filter, ct).ConfigureAwait(false)), null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, $"{runsGate} denies you this count.");
        }
    }
}
