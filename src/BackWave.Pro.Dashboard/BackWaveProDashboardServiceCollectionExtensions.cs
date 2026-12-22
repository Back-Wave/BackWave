using BackWave.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

/// <summary>
/// Registration entry point for BackWave Pro's dashboard surfaces. Call
/// <see cref="AddBackWaveProDashboard(IServiceCollection)"/> during startup, after the BackWave Pro registration that
/// evaluates the license, to light up the Pro additions to the BackWave dashboard. The additions
/// attach through the dashboard's own extension points — the base dashboard needs no change to show
/// them: the Workflows surface (its list, graph, and cancel action) and the unlicensed-Pro banner.
/// </summary>
public static class BackWaveProDashboardServiceCollectionExtensions
{
    /// <summary>
    /// Registers BackWave Pro's dashboard surfaces into the application's service container. Once
    /// registered, the BackWave dashboard gains the Workflows surface — the workflow list, the graph
    /// view, and the cancel-workflow action — and shows the unlicensed-Pro banner whenever the Pro
    /// license is not valid (and nothing extra once it is valid). The Workflows surface appears because
    /// the package is installed, not because of license state; the banner is presentation-only.
    /// Requires that BackWave Pro has already been registered (so the evaluated license is available to
    /// resolve). The Agents permissions keep their defaults, so every Agents surface and control is
    /// denied; use the overload that takes a configure callback to allow them.
    /// </summary>
    /// <param name="services">The service collection to register the Pro dashboard surfaces into.</param>
    /// <returns>The same <paramref name="services"/>, so registration calls can be chained.</returns>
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
    /// Registers BackWave Pro's dashboard surfaces, as the overload without a callback does, and sets
    /// the permissions of the Agents surfaces through <paramref name="configure"/>. Each permission
    /// denies by default. An Agents action works only when three checks allow it: the dashboard's
    /// <c>AuthorizeView</c>, the permission set here, and the Agents gate of the action set in
    /// <c>UseAgents</c>.
    /// </summary>
    /// <param name="services">The service collection to register the Pro dashboard surfaces into.</param>
    /// <param name="configure">
    /// Sets the Agents permissions on the options. It runs once, during this call. The options are
    /// registered as a singleton.
    /// </param>
    /// <returns>The same <paramref name="services"/>, so registration calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <example>
    /// <code>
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
        ArgumentNullException.ThrowIfNull(configure);
        var agents = new BackWaveAgentsDashboardOptions();
        configure(agents);
        services.AddSingleton(agents);
        services.AddBackWaveDashboardExtension<WorkflowDashboardExtension>();
        return services.AddBackWaveDashboardExtension<UnlicensedProBanner>();
    }
}
