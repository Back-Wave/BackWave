using System.Net;
using BackWave.Pro.Agents;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunPageCalloutTests
{
    public static TheoryData<AgentSlotKind, string?, string> SlotsWithoutANode() => new()
    {
        { AgentSlotKind.Governed, "page.refund", "The governed step of effect <b>page.refund</b> failed after 3 attempts." },
        { AgentSlotKind.PassThrough, null, "A system slot failed after 3 attempts." },
    };

    [Theory]
    [MemberData(nameof(SlotsWithoutANode))]
    public async Task TheFailedCallout_NamesASlotWithoutANodeByItsKind_AndPromisesNoRerun(AgentSlotKind kind, string? effect, string sentence)
    {
        var html = await RenderAsync(new FailedCallout(Dead(kind, null, effect), Rerun: null));

        Assert.Contains(sentence, html);
        Assert.DoesNotContain("A rerun runs", html);
        Assert.DoesNotContain("<b></b>", html);
    }

    [Fact]
    public async Task TheFailedCallout_PromisesARerun_OnlyWhenItOffersOne()
    {
        var slot = Dead(AgentSlotKind.Node, "Match", null);
        var rerun = new ActionButton("ag-dlg-failed-rerun", "Rerun Match", "primary", "AuthorizeRerun denied this request.", new ActionDialog("Rerun Match", "/rerun", "Rerun", ""));

        Assert.Contains("A rerun runs Match again from its checkpoint", await RenderAsync(new FailedCallout(slot, rerun)));
        Assert.DoesNotContain("A rerun runs", await RenderAsync(new FailedCallout(slot, Rerun: null)));
    }

    private static AgentSlotView Dead(AgentSlotKind kind, string? node, string? effect) => new()
    {
        ExecutionId = Guid.NewGuid(),
        Segment = Guid.NewGuid(),
        Kind = kind,
        Node = node,
        Effect = effect,
        Status = AgentSlotStatus.Failed,
        Attempts = 3,
        DueAt = Fixtures.T0,
    };

    private static async Task<string> RenderAsync(FailedCallout failed)
    {
        var run = Fixtures.Run(new SlotChain(), AgentRunStatus.Failed, failure: "it failed");
        var model = new AgentRunPageModel.Shown("/backwave", run.RunId)
        {
            Now = Fixtures.T0,
            Run = run,
            Query = AgentRunQuery.Default,
            Meters = [],
            Callouts = new RunCallouts(null, null, null, failed, null, null),
            HeaderButtons = [],
            Children = new ChildRunsView.Listed(new AgentRunCount(0, AtLeast: false), null),
        };
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<AgentRunCallouts>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Model"] = model }))).ToHtmlString());
        return WebUtility.HtmlDecode(html);
    }
}
