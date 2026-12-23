using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentActionButtonTests
{
    [Fact]
    public async Task ADialogWithNoField_FocusesClose_SoAnEnterThatOpensItDoesNotAlsoConfirmIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var page = await host.TextAsync($"/backwave/agents/runs/{run:D}");

        var approvals = Dialog().Matches(page).Select(m => m.Value).Where(d => d.Contains("/approve\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(approvals);
        Assert.All(approvals, dialog => Assert.Matches("<button type=\"button\"[^>]*autofocus[^>]*>Close</button>", dialog));
        Assert.DoesNotMatch("<button type=\"submit\"[^>]*autofocus", page);
    }

    [Fact]
    public async Task ALockedButton_OpensItsReason_InAPopoverAnchoredToIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Approve = false });
        var run = await host.StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var page = await host.TextAsync($"/backwave/agents/runs/{run:D}");

        var locked = Locked().Matches(page).ToList();
        Assert.NotEmpty(locked);
        Assert.All(locked, button =>
        {
            var id = button.Groups["id"].Value;
            Assert.Equal($"--{id}", button.Groups["anchor"].Value);
            Assert.Contains($"<div id=\"{id}-why\" popover class=\"ag-act__why\" style=\"position-anchor:--{id}\">{button.Groups["title"].Value}</div>", page);
        });
    }

    [GeneratedRegex(@"<button type=""button""[^>]*ag-act--denied""[^>]*title=""(?<title>[^""]+)""[^>]*popovertarget=""(?<id>[^""]+)-why""[^>]*style=""anchor-name:(?<anchor>[^""]+)""")]
    private static partial Regex Locked();

    [GeneratedRegex(@"<div id=""[^""]+"" popover[\s\S]*?</form>")]
    private static partial Regex Dialog();
}
