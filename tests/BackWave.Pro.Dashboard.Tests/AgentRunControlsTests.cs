using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunControlsTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    [Fact]
    public async Task TheControlsTable_ScrollsInsideItsCard_AndARowOutsideTheCallersView_SaysWhyItHasNoButton()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every wait",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var page = await host.TextAsync($"/backwave/agents/runs/{run:D}?tab=controls");

        Assert.Matches("<div class=\"ptable-scroll\">\\s*<table class=\"ptable\">", page);
        var row = Assert.Single(Row().Matches(page).Select(m => m.Value), r => r.Contains("Quarantine", StringComparison.Ordinal));
        Assert.Contains("outside your view", row);
    }

    [Fact]
    public async Task EachCellOfAControlRow_NamesItsColumn_ForThePhoneCardLayout()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "looks forged",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var page = await host.TextAsync($"/backwave/agents/runs/{run:D}?tab=controls");

        var row = Assert.Single(Row().Matches(page).Select(m => m.Value));
        Assert.Equal(
            ["verb", "scope", "actor · reason", "applied", "runs", "action"],
            Cell().Matches(row).Select(m => m.Groups[1].Success ? m.Groups[1].Value : "(none)"));
    }

    [GeneratedRegex(@"<tr>\s*<td data-label=""verb""><span class=""bw-badge[\s\S]*?</tr>")]
    private static partial Regex Row();

    [GeneratedRegex(@"<td\b(?:[^>]*?\bdata-label=""([^""]*)"")?[^>]*>")]
    private static partial Regex Cell();
}
