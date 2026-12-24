using System.Text.RegularExpressions;
using BackWave.Core;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunPageHoldTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    [Fact]
    public async Task TheHoldCallout_NamesTheOldestQuarantine_AsTheEngineDoes_NotTheLowestId()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var (older, newer) = (Guid.Parse("f0000000-0000-4000-8000-000000000001"), Guid.Parse("00000000-0000-4000-8000-000000000002"));
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            ControlId = older, Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "applied first",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            ControlId = newer, Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "erin", Reason = "applied second",
        });

        var page = await host.TextAsync(Page(run));
        Assert.Matches("by <b class=\"ag-nobr\">dana</b><span data-bw-text>, [^<]*</span>: “applied first”", page);
        Assert.DoesNotContain("by <b class=\"ag-nobr\">erin</b>", page);
        Assert.Contains($"action=\"{Page(run)}/controls/{older:D}/release\"", page);
        Assert.DoesNotContain($"/controls/{newer:D}/", page);
    }

    [Fact]
    public async Task TheHoldCallout_NamesTheQuarantineTheHoldSlotCommitted_AndNoneWithoutAHoldSlot_WhenTheGateAllowsTheExplainReadButNotTheList()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeView = (request, _) => ValueTask.FromResult(request is not AgentOperatorRequest.List),
        });
        var held = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(held, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var committed = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "freeze acme",
        });
        await host.UntilAsync(held, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        await host.Agents.SignalAsync(held, new Go("ops"), "go-held");
        await host.UntilSlotAsync(held, s => s.Decision is AgentSlotDecision.Hold { ControlId: var id } && id == committed.ControlId);
        var later = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(held), Actor = "erin", Reason = "this run too",
        });

        var page = await host.TextAsync(Page(held));
        Assert.Contains("“freeze acme”", page);
        Assert.DoesNotContain("“this run too”", page);
        Assert.Contains($"action=\"{Page(held)}/controls/{committed.ControlId:D}/release\"", page);
        Assert.DoesNotContain($"/controls/{later.ControlId:D}/", page);

        var waiting = await host.StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", "globex")]));
        await host.UntilAsync(waiting, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var first = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(waiting), Actor = "dana", Reason = "applied first",
        });
        await host.UntilAsync(waiting, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        var second = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "applied second",
        });

        var unnamed = await host.TextAsync(Page(waiting));
        Assert.DoesNotContain("“applied first”", unnamed);
        Assert.DoesNotContain("“applied second”", unnamed);
        Assert.DoesNotContain($"/controls/{first.ControlId:D}/", unnamed);
        Assert.DoesNotContain($"/controls/{second.ControlId:D}/", unnamed);
    }

    [Fact]
    public async Task AControlOutsideAFilteredCallersView_HasNoEndButton_AndNoNeverLiftedNote_WhileARevokeKeepsIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var outside = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every page-wait run",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var controls = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Contains("every page-wait run", controls);
        Assert.DoesNotContain($"/controls/{outside.ControlId:D}/", controls);
        Assert.DoesNotContain("never lifted", controls);

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Revoke, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "no more refunds",
        });
        Assert.Single(NeverLifted().Matches(await host.TextAsync($"{Page(run)}?tab=controls")));
    }

    [Fact]
    public async Task TheReleaseGatePill_IsNotAsked_WhenEachMatchingQuarantineReachesRunsOutsideAFilteredCallersView()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every page-wait run",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var controls = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Matches(
            @"ag-gate-pill--na"">\s*AuthorizeRelease · not asked: each quarantine that matches this run also reaches runs outside your view</span>", controls);
        Assert.DoesNotContain("/release\"", controls);
    }

    [Fact]
    public async Task TheAttemptsTab_CountsTheAttempts_AlsoForAStepThatHasStartedNone()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var wait = await host.StartAsync<PageWaitAgent>(Acme);
        var fan = await host.StartAsync<PageFanAgent>(Acme);
        var waiting = (await host.UntilAsync(wait, r => r.Wait?.Reason == AgentWaitReason.Signal)).Wait!.ExecutionId!.Value;
        var ran = (await host.DoneAsync(fan)).History[^1].ExecutionId;

        Assert.Contains(">Attempts (0)<", await host.TextAsync($"{Page(wait)}?sel={waiting:D}"));
        Assert.Contains(">Attempts (1)<", await host.TextAsync($"{Page(fan)}?sel={ran:D}"));
    }

    [Fact]
    public async Task EachDialogId_NamesTheControlTheExecutionOrTheApprovalItActsOn()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        var waiting = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal)).Wait!.ExecutionId!.Value;
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "pause it",
        });
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "freeze acme",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        var refund = await host.StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "globex")]));
        var hash = (await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;

        var controls = DialogIds(await host.TextAsync($"{Page(run)}?tab=controls"));
        Assert.Equal(
            new[] { $"ag-dlg-control-{disable.ControlId:D}", $"ag-dlg-control-{quarantine.ControlId:D}" }.Order(StringComparer.Ordinal),
            controls.Where(id => id.StartsWith("ag-dlg-control-", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        var page = DialogIds(await host.TextAsync($"{Page(run)}?sel={waiting:D}"));
        Assert.Contains($"ag-dlg-hold-{quarantine.ControlId:D}", page);
        Assert.Contains($"ag-dlg-exec-cancel-{waiting:D}", page);
        Assert.Contains($"ag-dlg-run-cancel-{run:D}", page);
        Assert.Contains($"ag-dlg-callout-{hash}-approve", DialogIds(await host.TextAsync(Page(refund))));
    }

    private static List<string> DialogIds(string html) => [.. DialogId().Matches(html).Select(m => m.Groups[1].Value)];

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    [GeneratedRegex("<div id=\"([^\"]+)\" popover")]
    private static partial Regex DialogId();

    [GeneratedRegex("never lifted")]
    private static partial Regex NeverLifted();
}
