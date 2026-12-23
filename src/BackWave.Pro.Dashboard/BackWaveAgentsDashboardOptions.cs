using BackWave.Pro.Agents;
using Microsoft.AspNetCore.Http;

namespace BackWave.Pro.Dashboard;

/// <summary>
/// The permissions of the Agents surfaces of the BackWave dashboard. Each one decides for the HTTP
/// caller, and each one denies by default, so nothing about agent runs shows and no control works until
/// you allow it. Set them through <c>AddBackWaveProDashboard(options => ...)</c>.
/// </summary>
/// <remarks>
/// A permission here decides who the caller is allowed to be. It does not replace the Agents gates
/// (<see cref="AgentControlGates"/>), which decide what may be done and cannot see the HTTP caller. An
/// action works only when both allow it: the permission here, and the Agents gate of that action.
/// Both deny by default. The dashboard's own <c>AuthorizeView</c> must also allow the caller, or no
/// dashboard page shows at all.
/// </remarks>
public sealed class BackWaveAgentsDashboardOptions
{
    /// <summary>
    /// Decides whether the caller sees agent runs: the Agents navigation entry, the runs list, and a run
    /// page. Return <see cref="AgentViewAccess.Everything"/> to show every run,
    /// <see cref="AgentViewAccess.Only"/> to show only the runs of some scope attributes (for example
    /// one tenant), or <see langword="null"/> to hide the surface. Defaults to <see langword="null"/>
    /// for every caller.
    /// </summary>
    public Func<HttpContext, ValueTask<AgentViewAccess?>> AuthorizeViewAgents { get; set; }
        = static _ => ValueTask.FromResult<AgentViewAccess?>(null);

    /// <summary>
    /// Decides what the caller sees of the governance audit trail of agent runs. Return a
    /// <see cref="GovernanceAccess"/> to show the records it allows, or <see langword="null"/> to hide
    /// the audit. The Agents gate <see cref="AgentControlGates.AuthorizeViewGovernance"/> must also
    /// allow the read. Defaults to <see langword="null"/> for every caller.
    /// </summary>
    public Func<HttpContext, ValueTask<GovernanceAccess?>> AuthorizeViewAgentGovernance { get; set; }
        = static _ => ValueTask.FromResult<GovernanceAccess?>(null);

    /// <summary>
    /// Decides whether the caller may take one control action on agent runs, such as a cancel or a
    /// drain. The Agents gate of the same action must also allow it. Defaults to denying every action
    /// to every caller.
    /// </summary>
    public Func<HttpContext, AgentAction, ValueTask<bool>> AuthorizeAgentAction { get; set; }
        = static (_, _) => ValueTask.FromResult(false);

    /// <summary>
    /// Decides whether the caller may approve or reject one action that waits for approval. The
    /// approver is the caller the dashboard resolves, and the approval's own approver check still
    /// runs. Defaults to denying every approval to every caller.
    /// </summary>
    public Func<HttpContext, AgentPendingApproval, ValueTask<bool>> AuthorizeApprove { get; set; }
        = static (_, _) => ValueTask.FromResult(false);
}

/// <summary>
/// What <see cref="BackWaveAgentsDashboardOptions.AuthorizeViewAgents"/> lets the caller see: every
/// agent run, or only the runs that started with some scope attributes.
/// </summary>
public sealed record AgentViewAccess
{
    private AgentViewAccess(ScopeAttributes filter) => Filter = filter;

    /// <summary>Every agent run, whatever its scope attributes.</summary>
    public static AgentViewAccess Everything { get; } = new(ScopeAttributes.Empty);

    /// <summary>
    /// Only the runs that started with every one of <paramref name="attributes"/>. The runs list, its
    /// counts, and the child runs show only those runs. The page of any other run answers Not Found while the
    /// <see cref="AgentControlGates.AuthorizeViewRuns"/> gate allows the read of its steps; while the gate denies
    /// it, every run page names the gate and shows no run data. On a run page, a budget that also counts runs
    /// outside these attributes, such as a global or an agent budget, shows no amounts, and the Controls tab
    /// counts only this run as held by a control that also reaches runs outside them. A control action reaches
    /// only scopes inside these attributes. A control other than a drain on a run also holds or ends its child
    /// runs, and a child run keeps every scope attribute of its parent, so it is inside these attributes too.
    /// </summary>
    /// <param name="attributes">At least one scope attribute, for example <c>tenant=acme</c>.</param>
    /// <returns>The access.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="attributes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="attributes"/> is empty. Use <see cref="Everything"/> to see every run.
    /// </exception>
    public static AgentViewAccess Only(ScopeAttributes attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return attributes.Count > 0
            ? new(attributes)
            : throw new ArgumentException("A filtered access names at least one scope attribute. Use AgentViewAccess.Everything to see every run.", nameof(attributes));
    }

    /// <summary>The scope attributes every visible run must have; empty for every run.</summary>
    public ScopeAttributes Filter { get; }
}

/// <summary>
/// A control action on agent runs that <see cref="BackWaveAgentsDashboardOptions.AuthorizeAgentAction"/>
/// decides. Each one has its own dashboard action. <see cref="Lift"/> asks the Agents gate of the
/// control it lifts, and every other action has its own Agents gate.
/// </summary>
public enum AgentAction
{
    /// <summary>Apply a cancel control: its runs refuse to start, or end as cancelled.</summary>
    Cancel,

    /// <summary>Apply a quarantine control: its runs refuse to start, or freeze until a release.</summary>
    Quarantine,

    /// <summary>Apply a disable control: its runs refuse to start, or pause until the disable is lifted.</summary>
    Disable,

    /// <summary>Apply a drain control: its runs refuse to start, or end as drained.</summary>
    Drain,

    /// <summary>Apply a revoke control: its runs may not use one capability, or any capability.</summary>
    Revoke,

    /// <summary>Lift a cancel, a disable, or a drain control.</summary>
    Lift,

    /// <summary>Release a quarantine, the only way a quarantine ends.</summary>
    Release,

    /// <summary>Rerun a node execution, or every in-flight execution of a run.</summary>
    Rerun,

    /// <summary>Create or change a budget. Raising a budget lets the runs it held spend again.</summary>
    SetBudget,
}
