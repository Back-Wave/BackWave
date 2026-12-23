using System.Globalization;
using BackWave.Pro.Agents;
using Microsoft.AspNetCore.Components;

namespace BackWave.Pro.Dashboard;

// The graph-fit script is a C# raw string literal here rather than in the .razor @code
// block, so the C# compiler (not the per-target-framework Razor parser) reads it.

/// <summary>
/// The BackWave Pro agent run page: the run's header, its callouts and budget meters, and its Execution, Timeline,
/// State, Audit, and Controls tabs. Not consumer API: the Pro dashboard renders it at <c>agents/runs/{runId}</c>.
/// </summary>
public partial class AgentRunDetail
{
    /// <summary>The page model the run page's loader built. Not consumer API.</summary>
    [Parameter, EditorRequired] public object Model { get; set; } = null!;

    /// <summary>True when the page refreshes in place over Server-Sent Events.</summary>
    [Parameter] public bool Live { get; set; }

    /// <summary>True to render only the live region, for one refresh.</summary>
    [Parameter] public bool ContentOnly { get; set; }

    private AgentRunPageModel Page => (AgentRunPageModel)Model;

    private static string Title(AgentRunPageModel page) => page switch
    {
        AgentRunPageModel.Shown shown => $"{shown.Run.Subject ?? shown.Run.Agent} · {AgentRunText.Short(shown.RunId)}",
        _ => $"Agent run {AgentRunText.Short(page.RunId)}",
    };

    private static AgentRunTab[] Tabs(AgentRunPageModel.Shown view) => view.AuditShown
        ? [AgentRunTab.Execution, AgentRunTab.Timeline, AgentRunTab.State, AgentRunTab.Audit, AgentRunTab.Controls]
        : [AgentRunTab.Execution, AgentRunTab.Timeline, AgentRunTab.State, AgentRunTab.Controls];

    // Execution and Timeline show the same steps, so a switch between them keeps the selection and the step filters.
    // Every tab link drops the Audit page (After), so each tab opens at its first page.
    private static AgentRunQuery TabQuery(AgentRunQuery query, AgentRunTab tab) => tab switch
    {
        _ when tab == query.Tab => query with { After = 0 },
        AgentRunTab.Execution or AgentRunTab.Timeline when query.Tab is AgentRunTab.Execution or AgentRunTab.Timeline
            => AgentRunQuery.Default with { Tab = tab, Sel = query.Sel, System = query.System, AllSteps = query.AllSteps, Compress = query.Compress },
        AgentRunTab.Execution => query with { Tab = tab, After = 0 },
        _ => AgentRunQuery.Default with { Tab = tab, Sel = query.Sel },
    };

    private static string Tab(AgentRunTab tab) => tab switch
    {
        AgentRunTab.Timeline => "Timeline",
        AgentRunTab.State => "State",
        AgentRunTab.Audit => "Audit",
        AgentRunTab.Controls => "Controls",
        _ => "Execution",
    };

    private static string WaitTone(AgentWaitReason reason)
        => reason is AgentWaitReason.Quarantined or AgentWaitReason.BudgetExhausted ? "red" : "amber";

    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string MeterFoot(Meter meter)
    {
        var foot = meter.Mode;
        if (meter.Percent is { } percent)
        {
            foot += $" · {Math.Round(percent).ToString(CultureInfo.InvariantCulture)}% used";
        }
        if (meter is { Over: true, Limit: { } limit })
        {
            foot += $" · over by {Count(meter.Consumed - limit)}";
        }
        if (meter.Reserved > 0)
        {
            foot += $" · {Count(meter.Reserved)} reserved in flight";
        }
        if (meter.Mode == "Soft")
        {
            foot += " · may overrun by calls in flight";
        }
        if (meter.Holds is { } holds)
        {
            foot += $" · {holds}";
        }
        return foot;
    }

    private static string Percent(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private const string FitScript =
        """
        <script>
        (function () {
            function fit() {
                document.querySelectorAll('.ag-g-canvas').forEach(function (c) {
                    var w = +c.dataset.w, h = +c.dataset.h, avail = c.parentElement.clientWidth - 8;
                    var s = Math.max(0.62, Math.min(1, avail / w));
                    c.style.transform = 'scale(' + s + ')';
                    c.style.transformOrigin = '0 0';
                    c.style.marginRight = (-(1 - s) * w) + 'px';
                    c.style.marginBottom = (-(1 - s) * h) + 'px';
                    c.style.marginLeft = s * w < avail ? ((avail - s * w) / 2) + 'px' : '0px';
                });
            }
            fit();
            window.addEventListener('resize', fit);
            document.addEventListener('keydown', function (e) {
                if (e.key === ' ' && e.target.matches && e.target.matches('a[role=switch]')) {
                    e.preventDefault();
                    e.target.click();
                }
            });
            document.addEventListener('input', function (e) {
                var form = e.target.form, out = form && form.querySelector('output[for]');
                if (!out) return;
                var reason = form.elements.reason.value.trim();
                out.querySelector('[data-ag-req=scope]').textContent = form.elements.scope.selectedOptions[0].dataset.req;
                out.querySelector('[data-ag-req=reason]').textContent = reason ? JSON.stringify(reason) : '…';
            });
            var live = document.getElementById('bw-live');
            if (live && window.MutationObserver) new MutationObserver(fit).observe(live, { childList: true });
        })();
        </script>
        """;
}
