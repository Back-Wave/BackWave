using BackWave.Dashboard;
using BackWave.Pro.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

/// <summary>
/// Registration entry point for the BackWave Pro surfaces of the BackWave dashboard. Call
/// <see cref="AddBackWaveProDashboard(IServiceCollection, Action{BackWaveAgentsDashboardOptions})"/> during startup,
/// after the BackWave Pro registration that evaluates the license. The surfaces attach through the dashboard's
/// extension points, so the base dashboard needs no change to show them: the Workflows surface (the workflow list,
/// the graph view, and the cancel-workflow action), the agent run page with the forms that act on a run, and the
/// unlicensed-Pro banner.
/// </summary>
public static class BackWaveProDashboardServiceCollectionExtensions
{
    /// <summary>
    /// Registers the BackWave Pro dashboard surfaces with every Agents permission at its default, which denies. The
    /// dashboard gains the Workflows surface (the workflow list, the graph view, and the cancel-workflow action), the
    /// agent run page at <c>{dashboard path}/agents/runs/{runId}</c>, and the unlicensed-Pro banner, which shows only
    /// while the Pro license is not valid. The Workflows surface shows because the package is installed, whatever the
    /// license state. With the default permissions, the agent run page answers Not Found and every Agents action is
    /// refused. To allow them, use <see cref="AddBackWaveProDashboard(IServiceCollection, Action{BackWaveAgentsDashboardOptions})"/>.
    /// Register BackWave Pro first, so the evaluated license resolves.
    /// </summary>
    /// <param name="services">The service collection to register the Pro dashboard surfaces into.</param>
    /// <returns>The same <paramref name="services"/>, so registration calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    /// <example>
    /// <code>
    /// builder.Services
    ///     .AddBackWave(/* ... */)
    ///     .AddBackWavePro(builder.Configuration["BackWave:ProLicense"]);
    /// builder.Services.AddBackWaveProDashboard();
    /// </code>
    /// </example>
    public static IServiceCollection AddBackWaveProDashboard(this IServiceCollection services)
        => services.AddBackWaveProDashboard(static _ => { });

    /// <summary>
    /// Registers the BackWave Pro dashboard surfaces, as the overload without a callback does, and sets the
    /// permissions of the Agents surfaces through <paramref name="configure"/>. Each permission denies by default.
    /// The dashboard's own <c>AuthorizeView</c> must also allow the caller, or no dashboard page shows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent run page at <c>{dashboard path}/agents/runs/{runId}</c> shows a run when
    /// <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/> returns an access whose filter the run's scope
    /// attributes match, and the <see cref="AgentControlGates.AuthorizeViewRuns"/> gate set in <c>UseAgents</c> allows
    /// the read of the run's steps. When <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/> returns
    /// <see langword="null"/>, the page answers Not Found. When the gate denies the read, the page names the gate and
    /// shows no run data for every run id, also for a run that does not exist or that is outside the filter. When the
    /// gate allows it, the page answers Not Found for a run that does not exist and for a run outside the filter. The
    /// same gate decides the agent's definition and the run's budgets: when it denies the definition, the page draws
    /// the graph from the steps alone, and when it denies the budgets, the page shows no budget meter and offers no
    /// budget change. For a caller whose access has a filter, a budget meter shows amounts only for a budget that
    /// counts no run outside the filter: the run's own budget, and the budget of the scope attribute of a filter that
    /// names exactly one. The page names each other budget the run draws on, such as a global or an agent budget,
    /// without its amounts. The hold callout and the Controls tab name the controls that hold the run when the
    /// <see cref="AgentControlGates.AuthorizeView"/> gate allows the explain read.
    /// </para>
    /// <para>
    /// The State tab and the state views of the step inspector show a state only when the dashboard's
    /// <c>AuthorizeViewSensitiveData</c> permission allows the caller, the host exposes sensitive data, and the
    /// <see cref="AgentControlGates.AuthorizeViewRunState"/> gate allows the read.
    /// </para>
    /// <para>
    /// The Agent runs list at <c>{dashboard path}/agents/runs</c> and its sidebar entry show when
    /// <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/> returns an access; otherwise the list answers
    /// Not Found and the sidebar has no entry. The dashboard asks it on every full dashboard page to decide the entry.
    /// The list shows runs, their counts, and their budget meters only when the
    /// <see cref="AgentControlGates.AuthorizeViewRuns"/> gate allows the list of runs; otherwise it names the gate and
    /// shows no run and no Active controls card. A caller whose access has a filter sees only the runs inside it. When the
    /// list shows, the Active controls card shows the active controls if the <see cref="AgentControlGates.AuthorizeView"/>
    /// gate allows their list, and a caller whose access has a filter sees there only the controls on the scope
    /// attribute of a filter that names exactly one. A lift or a release from the card needs <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/>, the
    /// <see cref="AgentControlGates.AuthorizeView"/> gate, the permission
    /// <see cref="BackWaveAgentsDashboardOptions.AuthorizeAgentAction"/> for the action, and the Agents gate of the
    /// action; a caller whose access has a filter can end only a control on the scope attribute of a filter that names
    /// exactly one. The action reads no run, so the <see cref="AgentControlGates.AuthorizeViewRuns"/> gate does not
    /// decide it.
    /// </para>
    /// <para>
    /// On the run page, a control action (cancel, quarantine, disable, drain, lift, release, rerun, or a budget change)
    /// works only when each of these allows it: <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/>, with the run inside
    /// its filter; the <see cref="AgentControlGates.AuthorizeViewRuns"/> gate; for a lift or a release, the
    /// <see cref="AgentControlGates.AuthorizeView"/> gate, because the page reads the controls that match the run again
    /// before it ends one; the permission <see cref="BackWaveAgentsDashboardOptions.AuthorizeAgentAction"/> for the
    /// action; and the Agents gate of the action set in <c>UseAgents</c>. A caller whose access has a filter acts only
    /// on scopes that the filter covers: the run, an execution of the run, and the scope attribute of a filter that
    /// names exactly one. It can end only a control on such a scope, and set only the run's own budget or the budget of
    /// that scope attribute. A control other than a drain on the run, or on the execution that waits for a child run,
    /// also holds or ends each child run the run started and each run below those. A child run keeps every scope
    /// attribute of its parent, so it is inside the caller's filter too.
    /// </para>
    /// <para>
    /// Approve and reject need <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/>, with the run inside
    /// its filter, the <see cref="AgentControlGates.AuthorizeViewRuns"/> gate, and
    /// <see cref="BackWaveAgentsDashboardOptions.AuthorizeApprove"/> for the pending approval. No Agents control gate
    /// decides an answer. The approver is the actor the dashboard resolves for the caller, and the app's approver
    /// check, set with <c>CheckApprover</c> in <c>UseGovernance</c>, still decides whether it accepts that approver.
    /// </para>
    /// <para>
    /// The forms post with an antiforgery token, so the host must register the antiforgery services, for example with
    /// <c>services.AddAntiforgery()</c>. Without them, a run page that has a form to show fails.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to register the Pro dashboard surfaces into.</param>
    /// <param name="configure">
    /// Sets the Agents permissions on the options. It runs once, during this call. The options are
    /// registered as a singleton.
    /// </param>
    /// <returns>The same <paramref name="services"/>, so registration calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="configure"/> is null.</exception>
    /// <example>
    /// <code>
    /// builder.Services.AddAntiforgery();
    /// builder.Services.AddBackWaveProDashboard(agents =>
    /// {
    ///     agents.AuthorizeViewAgents = http => ValueTask.FromResult&lt;AgentViewAccess?&gt;(
    ///         http.User.IsInRole("ops") ? AgentViewAccess.Everything : null);
    ///     agents.AuthorizeAgentAction = (http, action) => ValueTask.FromResult(
    ///         http.User.IsInRole("ops") &amp;&amp; action is AgentAction.Drain or AgentAction.Lift);
    /// });
    /// </code>
    /// </example>
    public static IServiceCollection AddBackWaveProDashboard(
        this IServiceCollection services, Action<BackWaveAgentsDashboardOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var agents = new BackWaveAgentsDashboardOptions();
        configure(agents);
        services.AddSingleton(agents);
        services.AddBackWaveDashboardExtension<WorkflowDashboardExtension>();
        services.AddBackWaveDashboardExtension<AgentsDashboardExtension>();
        return services.AddBackWaveDashboardExtension<UnlicensedProBanner>();
    }
}
