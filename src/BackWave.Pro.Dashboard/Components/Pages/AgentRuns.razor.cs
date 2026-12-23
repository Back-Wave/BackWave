using System.Globalization;
using BackWave.Pro.Agents;
using Microsoft.AspNetCore.Components;

namespace BackWave.Pro.Dashboard;

/// <summary>
/// The BackWave Pro agent runs list: the stat cards, the status tabs with their counts, the agent and attribute filter,
/// one page of runs, and the active controls. Not consumer API: the Pro dashboard renders it at <c>agents/runs</c>.
/// </summary>
public partial class AgentRuns
{
    /// <summary>The page model the runs list's loader built. Not consumer API.</summary>
    [Parameter, EditorRequired] public object Model { get; set; } = null!;

    /// <summary>True when the page refreshes in place over Server-Sent Events.</summary>
    [Parameter] public bool Live { get; set; }

    /// <summary>True to render only the live region, for one refresh.</summary>
    [Parameter] public bool ContentOnly { get; set; }

    private AgentRunsPageModel Page => (AgentRunsPageModel)Model;

    private static readonly RenderFragment Chevron = builder => builder.AddMarkupContent(
        0,
        """<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M18 9.00005C18 9.00005 13.5811 15 12 15C10.4188 15 6 9 6 9"/></svg>""");

    private static string SubLine(AgentRunSummary run)
    {
        // A no-break space keeps each separator on the line of the part before it, so a narrow column never
        // starts a line with a dot.
        var line = run.Version > 0 ? $"{run.Agent} v{run.Version}" : run.Agent;
        line += $"\u00A0· {AgentRunText.Short(run.RunId)}";
        return run.Principal is { } principal ? $"{line}\u00A0· {principal}" : line;
    }

    private static string EmptyText(AgentRunsPageModel.Shown view) => view switch
    {
        { Query.After: not null } => "No older runs match.",
        { Counts.Tabs: var tabs } when tabs[AgentRunsTab.All].Count == 0 && view.Query is { Agent: null, Attr: null }
            => "No agent run yet. A run shows here a few seconds after it starts.",
        { Query: { Agent: null, Attr: null } } => $"No run matches {AgentRunsTabs.Of(view.Query.Tab).Label}.",
        _ => $"No run matches {AgentRunsTabs.Of(view.Query.Tab).Label} with these filters.",
    };

    private static string MeterTitle(Meter meter)
        => $"{meter.Label} · {meter.Unit} {AgentRunsRows.Number(meter.Consumed)} / {AgentRunsRows.Number(meter.Limit ?? 0)} · {meter.Mode}";

    private static string Rounded(Meter meter) => Math.Round(meter.Percent ?? 0).ToString(CultureInfo.InvariantCulture) + "%";

    private static string Percent(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static string HiddenControls(int hidden) => hidden == 1
        ? "1 more control is hidden: its scope reaches runs outside your view."
        : $"{hidden} more controls are hidden: their scopes reach runs outside your view.";
}
