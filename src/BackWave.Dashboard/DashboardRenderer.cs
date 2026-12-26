using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackWave.Dashboard;

/// <summary>
/// Renders a Razor component to an HTML string via <see cref="HtmlRenderer"/> and writes it
/// through the existing middleware. Server-rendered only: no Blazor router, no SignalR
/// circuit, no WASM. The one client-side script the dashboard ships is the SSE
/// <c>EventSource</c> client that live views inline (see <c>DashboardLayout</c>); it swaps the
/// <c>#bw-live</c> region with fragments this same renderer produces (<see cref="RenderAsync"/>
/// with <c>document: false</c>). The component tree is still rendered top to bottom into a
/// string; the host integration contract is unchanged.
/// </summary>
internal static class DashboardRenderer
{
    /// <summary>Renders <typeparamref name="TComponent"/> (a full document root) to a complete HTML response string.</summary>
    public static Task<string> RenderDocumentAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        HttpContext context, IReadOnlyDictionary<string, object?> parameters)
        where TComponent : IComponent
        => RenderAsync(context, typeof(TComponent), parameters, document: true);

    /// <summary>
    /// Renders <paramref name="componentType"/> to an HTML string. When <paramref name="document"/>
    /// is true the doctype is prepended (a full page); when false the bare component markup is
    /// returned — the live-region fragment streamed over SSE.
    /// </summary>
    public static async Task<string> RenderAsync(
        HttpContext context,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType,
        IReadOnlyDictionary<string, object?> parameters,
        bool document)
    {
        var services = context.RequestServices;
        var loggerFactory = services.GetRequiredService<ILoggerFactory>();

        var hidden = document ? await HiddenNavAsync(context).ConfigureAwait(false) : DashboardHiddenNav.None;
        var clock = new DashboardRenderClock((services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
        RenderFragment page = builder =>
        {
            builder.OpenComponent<CascadingValue<DashboardRenderClock>>(0);
            builder.AddComponentParameter(1, nameof(CascadingValue<DashboardRenderClock>.Value), clock);
            builder.AddComponentParameter(2, nameof(CascadingValue<DashboardRenderClock>.IsFixed), true);
            builder.AddComponentParameter(3, nameof(CascadingValue<DashboardRenderClock>.ChildContent), (RenderFragment)(inner =>
            {
                inner.OpenComponent(0, componentType);
                foreach (var (name, value) in parameters)
                {
                    inner.AddComponentParameter(1, name, value);
                }
                inner.CloseComponent();
            }));
            builder.CloseComponent();
        };

        await using var renderer = new HtmlRenderer(services, loggerFactory);
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer
                .RenderComponentAsync<CascadingValue<DashboardHiddenNav>>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(CascadingValue<DashboardHiddenNav>.Value)] = hidden,
                    [nameof(CascadingValue<DashboardHiddenNav>.IsFixed)] = true,
                    [nameof(CascadingValue<DashboardHiddenNav>.ChildContent)] = page,
                }))
                .ConfigureAwait(false);
            return output.ToHtmlString();
        }).ConfigureAwait(false);

        // HtmlRenderer emits the component markup (starting at <html>); the doctype is not a
        // component, so it is prepended here for full-document renders.
        return document ? "<!DOCTYPE html>\n" + markup : markup;
    }

    private static async Task<DashboardHiddenNav> HiddenNavAsync(HttpContext context)
    {
        HashSet<string>? hidden = null;
        foreach (var entry in context.RequestServices.GetServices<IDashboardExtension>().SelectMany(e => e.NavEntries() ?? []))
        {
            if (entry.Visible is { } visible && !await ShowsAsync(context, entry.Key, visible).ConfigureAwait(false))
            {
                (hidden ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.Key);
            }
        }
        return hidden is null ? DashboardHiddenNav.None : new DashboardHiddenNav(hidden);
    }

    private static async ValueTask<bool> ShowsAsync(HttpContext context, string key, Func<HttpContext, ValueTask<bool>> visible)
    {
        try
        {
            return await visible(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DashboardRenderer))
                .LogWarning(exception, "The Visible check of dashboard nav entry {NavKey} threw, so the entry is hidden.", key);
            return false;
        }
    }
}

internal sealed record DashboardHiddenNav(IReadOnlySet<string> Keys)
{
    public static DashboardHiddenNav None { get; } = new(new HashSet<string>());
}

/// <summary>
/// The one instant a render reads as "now", cascaded to every component of a page or live fragment
/// so that every short time on it is judged against the same moment. It comes from the host's
/// <see cref="TimeProvider"/> when one is registered, and from the system clock otherwise.
/// </summary>
/// <param name="Now">The render instant.</param>
internal sealed record DashboardRenderClock(DateTimeOffset Now);
