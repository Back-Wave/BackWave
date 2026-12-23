using BackWave.Dashboard;
using BackWave.Monitor;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

internal static class AgentRunsLoader
{
    private const int PageSize = 50;

    private const int HeldCap = 200;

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

        AgentRunsCounts? counts;
        AgentRunPage page;
        try
        {
            (counts, page) = scope switch
            {
                RunsScope.Listed shown => (await CountAsync(monitor, shown, ct).ConfigureAwait(false), await PageAsync(
                    monitor, shown.Filter(tab), query.After, services.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize, ct).ConfigureAwait(false)),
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
        var spends = await SpendsAsync(services, catalog, @operator, page.Runs, ct).ConfigureAwait(false);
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
            Controls = await ControlsAsync(services, @operator, buttons, AgentRunReach.OfView(access), ct).ConfigureAwait(false),
        };
        if (!buttons.AnyLive)
        {
            return model;
        }
        return AgentFormTokens.Of(context) is var (field, token)
            ? model with { AntiforgeryField = field, AntiforgeryToken = token }
            : model with { FormsLocked = "Reload the page to act on a control." };
    }

    // Each count once: the tabs, then the wait reasons the stat cards add. The cards reuse the tab counts.
    // Reads one run past the page, so the list links to older runs only when one exists. A store whose page bound is
    // below that pages by its own bound.
    private static async Task<AgentRunPage> PageAsync(AgentMonitor monitor, AgentRunFilter filter, AgentRunCursor? after, int max, CancellationToken ct)
    {
        var limit = Math.Min(PageSize + 1, max);
        var page = await monitor.ListRunsAsync(new AgentRunListQuery { Filter = filter, After = after, Limit = limit }, ct).ConfigureAwait(false);
        if (limit <= PageSize)
        {
            return page;
        }
        return page.Runs.Count > PageSize
            ? new AgentRunPage([.. page.Runs.Take(PageSize)], new AgentRunCursor(page.Runs[PageSize - 1].StartedAt, page.Runs[PageSize - 1].RunId))
            : new AgentRunPage(page.Runs, null);
    }

    private static async Task<AgentRunsCounts> CountAsync(AgentMonitor monitor, RunsScope.Listed scope, CancellationToken ct)
    {
        var tabs = new Dictionary<AgentRunsTab, AgentRunCount>();
        foreach (var tab in AgentRunsTabs.All)
        {
            tabs[tab.Tab] = await monitor.CountRunsAsync(scope.Filter(tab.Filter), ct).ConfigureAwait(false);
        }
        var waits = new Dictionary<AgentWaitReason, AgentRunCount>();
        foreach (var reason in AgentRunsCounts.Counted)
        {
            waits[reason] = await monitor.CountRunsAsync(scope.Filter(new AgentRunFilter { WaitReason = reason }), ct).ConfigureAwait(false);
        }
        return new AgentRunsCounts(tabs, waits);
    }

    // One budget read for the whole page: the own budget of each row's run, in each unit the run's agent or the
    // governed effects spend. A row whose budgets the Agents gate denies the caller shows no meter.
    private static async Task<Dictionary<Guid, RunSpend>> SpendsAsync(
        IServiceProvider services, AgentCatalog catalog, AgentOperator @operator, IReadOnlyList<AgentRunSummary> runs, CancellationToken ct)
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
        if (keys.Count == 0 || services.GetRequiredService<IJobStore>() is not IBudgetStore store)
        {
            return spends;
        }
        var rows = await store.GetBudgetsAsync(keys.Keys, ct).ConfigureAwait(false);
        foreach (var byRun in rows.Where(r => keys.ContainsKey(r.BudgetKey)).GroupBy(r => keys[r.BudgetKey].RunId))
        {
            spends[byRun.Key] = AgentRunsRows.Spend(byRun.Key, byRun.Select(row => new AgentBudgetView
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

    private static async Task<ControlsCard> ControlsAsync(
        IServiceProvider services, AgentOperator @operator, AgentRunButtons buttons, AgentRunReach reach, CancellationToken ct)
    {
        var (gate, set, allows) = await @operator.AskAsync(new AgentOperatorRequest.List(), ct).ConfigureAwait(false);
        IReadOnlyList<AgentControl> controls;
        try
        {
            controls = allows ? await @operator.ListControlsAsync(ct).ConfigureAwait(false) : [];
        }
        catch (UnauthorizedAccessException)
        {
            return new ControlsCard(gate, Unset: false, Shown: false, [], 0);
        }
        if (!allows)
        {
            return new ControlsCard(gate, !set, Shown: false, [], 0);
        }
        var cap = Math.Min(HeldCap, services.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize);
        var lines = new List<ControlLine>();
        foreach (var control in controls.Where(c => reach.Covers(c.Scope)))
        {
            string? held = null;
            if (control.Verb is ControlVerb.Quarantine or ControlVerb.Disable)
            {
                var segments = await @operator.HoldSegmentsAsync(control.ControlId, cap, ct).ConfigureAwait(false);
                held = AgentRunsRows.Number(segments.Distinct().Count()) + (segments.Count >= cap ? "+" : "");
            }
            var button = await buttons.EndControlAsync("ag-dlg-ctl", control.ControlId, control.Verb, control.Scope, null, "", ct).ConfigureAwait(false);
            lines.Add(new ControlLine(control, held, button));
        }
        return new ControlsCard(gate, Unset: false, Shown: true, lines, controls.Count - lines.Count);
    }
}
