using BackWave.Dashboard;
using BackWave.Storage;
using Microsoft.AspNetCore.Http;

namespace BackWave.Pro.Dashboard;

internal sealed class AgentsDashboardExtension(BackWaveAgentsDashboardOptions agents) : IDashboardExtension
{
    public const string NavKey = "agent-runs";

    private const string Icon =
        """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="7" height="6" rx="1.5"/><rect x="14" y="14" width="7" height="6" rx="1.5"/><path d="M10 7h4a3 3 0 0 1 3 3v4M7 10v4a3 3 0 0 0 3 3h4"/></svg>""";

    public IEnumerable<DashboardNavEntry> NavEntries() =>
    [
        new(NavKey, "Agent runs", "/agents/runs") { Icon = Icon, After = "workflows", Visible = ViewsAgentsAsync },
    ];

    public IEnumerable<DashboardPageRoute> PageRoutes() =>
    [
        new() { Template = "agents/runs", Component = typeof(AgentRuns), Live = true, LoadAsync = AgentRunsLoader.LoadAsync },
        new() { Template = "agents/runs/{id}", Component = typeof(AgentRunDetail), Live = true, LoadAsync = AgentRunLoader.LoadAsync },
    ];

    public IEnumerable<DashboardActionRoute> ActionRoutes() =>
    [
        Apply(ControlVerb.Cancel),
        Apply(ControlVerb.Quarantine),
        Apply(ControlVerb.Disable),
        Apply(ControlVerb.Drain),
        Action("agents/runs/{id}/controls/{control}/lift", AgentAction.Lift, c => AgentRunActions.EndControlAsync(c, release: false)),
        Action("agents/runs/{id}/controls/{control}/release", AgentAction.Release, c => AgentRunActions.EndControlAsync(c, release: true)),
        Action("agents/runs/{id}/executions/{execution}/rerun", AgentAction.Rerun, AgentRunActions.RerunAsync),
        Action("agents/runs/{id}/budget", AgentAction.SetBudget, AgentRunActions.SetBudgetAsync),
        Action("agents/controls/{control}/lift", AgentAction.Lift, c => AgentRunActions.EndListedControlAsync(c, release: false)),
        Action("agents/controls/{control}/release", AgentAction.Release, c => AgentRunActions.EndListedControlAsync(c, release: true)),
        Answer("agents/runs/{id}/approve", approve: true),
        Answer("agents/runs/{id}/reject", approve: false),
    ];

    private DashboardActionRoute Apply(ControlVerb verb) => Action(
        $"agents/runs/{{id}}/{AgentRunButtons.Route(verb)}", AgentRunButtons.ActionOf(verb), c => AgentRunActions.ApplyAsync(c, verb));

    private DashboardActionRoute Action(string template, AgentAction action, Func<DashboardActionContext, Task<string>> handle) => new()
    {
        Template = template,
        Permission = _ => http => agents.AuthorizeAgentAction(http, action),
        HandleAsync = handle,
    };

    private DashboardActionRoute Answer(string template, bool approve) => new()
    {
        Template = template,
        Permission = _ => ViewsAgentsAsync,
        HandleAsync = c => AgentRunActions.AnswerAsync(c, approve),
    };

    private async ValueTask<bool> ViewsAgentsAsync(HttpContext http) => await agents.AuthorizeViewAgents(http).ConfigureAwait(false) is not null;
}
