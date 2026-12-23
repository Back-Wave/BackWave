using BackWave.Dashboard;
using BackWave.Storage;
using Microsoft.AspNetCore.Http;

namespace BackWave.Pro.Dashboard;

internal sealed class AgentsDashboardExtension(BackWaveAgentsDashboardOptions agents) : IDashboardExtension
{
    public IEnumerable<DashboardPageRoute> PageRoutes() =>
    [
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
