using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace BackWave.Dashboard.Components;

// Razor makes every .razor component public, and a referenced assembly's internal component is not
// a markup tag even with InternalsVisibleTo. So these are C# components behind RenderFragment helpers,
// which both dashboards call as @TableValue.Time(...) and @TableValue.WorkerId(...).
internal static class TableValue
{
    public static RenderFragment Time(DateTimeOffset? at) => builder =>
    {
        builder.OpenComponent<TimeValue>(0);
        builder.AddComponentParameter(1, nameof(TimeValue.At), at);
        builder.CloseComponent();
    };

    public static RenderFragment WorkerId(string? id) => builder =>
    {
        if (id is null)
        {
            builder.AddContent(0, DashboardGlossary.EmptyCell);
            return;
        }
        var (shown, hidden) = DashboardGlossary.SplitWorkerId(id);
        builder.OpenElement(1, "span");
        builder.AddAttribute(2, "class", "bw-wid");
        builder.AddAttribute(3, "title", id);
        builder.AddContent(4, shown);
        if (hidden.Length > 0)
        {
            builder.OpenElement(5, "span");
            builder.AddAttribute(6, "class", "bw-wid__tail");
            builder.AddContent(7, hidden);
            builder.CloseElement();
        }
        builder.CloseElement();
    };
}

internal sealed class TimeValue : ComponentBase
{
    [Parameter] public DateTimeOffset? At { get; set; }

    [CascadingParameter] private DashboardRenderClock? Clock { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (At is not { } at)
        {
            builder.AddContent(0, DashboardGlossary.EmptyCell);
            return;
        }
        var now = (Clock ?? throw new InvalidOperationException(
            "TimeValue renders only through DashboardRenderer, which cascades the render clock.")).Now;
        var full = DashboardGlossary.FullInstant(at);
        builder.OpenElement(1, "time");
        builder.AddAttribute(2, "class", "bw-time");
        // HTML allows at most 3 fraction digits in datetime; title and aria-label carry all of them.
        builder.AddAttribute(3, "datetime", at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF'Z'", CultureInfo.InvariantCulture));
        builder.AddAttribute(4, "title", full);
        builder.AddAttribute(5, "aria-label", full);
        builder.AddContent(6, DashboardGlossary.CompactInstant(at, now));
        builder.CloseElement();
    }
}
