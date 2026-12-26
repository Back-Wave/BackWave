using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunAuditTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    [Fact]
    public async Task AnApprovedRefund_NamesItsApprover_InThePlainApproverColumn_WithoutTheDetail()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Sensitive = false });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Equal(["bob"], Approvers().Matches(html).Select(m => m.Groups[1].Value));
        Assert.Matches(@"page\.refund allowed\s*<", html);
        Assert.DoesNotContain("<details", html);
        Assert.DoesNotContain("with the approval of", html);
        Assert.Contains("Detail hidden: it needs the dashboard's AuthorizeViewSensitiveData permission", WebUtilityDecode(html));
    }

    [Fact]
    public async Task TheDetail_IsDecoded_WhenBothSensitivePermissionsAllow()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        var ids = Regex.Matches(html, "<details class=\"ag-explain\" id=\"(audit-detail-\\d+)\">").Select(m => m.Groups[1].Value).ToList();
        Assert.True(ids.Count > 1, string.Join(",", ids));
        Assert.Equal(ids.Distinct(), ids);
        Assert.Contains("is allowed with the approval of", WebUtilityDecode(html));
        Assert.DoesNotContain("Detail hidden", html);
    }

    [Fact]
    public async Task EachRecordedTime_CarriesTheRecordsFullTime_FractionsIncluded_InItsTitleAndAccessibleName()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");
        var records = await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = run, Limit = 500 });

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        var expected = records.Select(r => r.RecordedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)).ToList();
        Assert.Contains(expected, full => full.Contains('.', StringComparison.Ordinal));
        Assert.Equal(expected, RecordedTimes().Matches(html).Select(m => m.Groups[1].Value));
        Assert.All(RecordedTimes().Matches(html), m => Assert.Equal(m.Groups[1].Value, m.Groups[2].Value));
    }

    [Fact]
    public async Task TheDetail_StaysHidden_WhenAuthorizeViewAgentGovernanceGrantsNoSensitiveData()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Audit = GovernanceAccess.Everything });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Equal(["bob"], Approvers().Matches(html).Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("<details", html);
        Assert.Contains("Detail hidden: AuthorizeViewAgentGovernance does not grant you sensitive data.", html);
    }

    [Fact]
    public async Task TheDetail_StaysHidden_AndTheNoteNamesTheAgentsGate_WhenThatGateGrantsNoSensitiveData()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = g => g.AuthorizeViewGovernance = (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything),
        });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Equal(["bob"], Approvers().Matches(html).Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("<details", html);
        Assert.Contains("Detail hidden: AuthorizeViewGovernance does not grant sensitive data.", html);
    }

    [Fact]
    public async Task ARecordOfAnExecution_LinksToThatExecutionOnTheExecutionTab()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");
        var governed = await host.SlotAsync(run, s => s.Kind == AgentSlotKind.Governed && s.Decision is AgentSlotDecision.Govern);

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Contains($"href=\"{Page(run)}?sel={governed.ExecutionId:D}\">exec {AgentRunText.Short(governed.ExecutionId)}</a>", html);
    }

    [Fact]
    public async Task TheAuditTab_IsAbsent_WhenTheDashboardPermissionIsNotSet()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Audit = null });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.DoesNotContain("tab=audit", html);
        Assert.DoesNotContain("Governance audit", html);
        Assert.DoesNotContain("bob", html);
        var tabs = Regex.Match(html, "<nav class=\"bw-tabs ag-page-tabs\".*?</nav>", RegexOptions.Singleline).Value;
        Assert.Equal(["Execution", "Timeline", "State", "Controls", "Child"], TabLinks().Matches(tabs).Select(m => m.Groups[2].Value));
    }

    [Theory]
    [InlineData(false, "is not set on this host, so it denies every request to read the audit.")]
    [InlineData(true, "denied you the audit records of this run.")]
    public async Task TheAuditTab_NamesTheAgentsGate_WhenItDenies(bool set, string sentence)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = g => g.AuthorizeViewGovernance = set ? (_, _) => ValueTask.FromResult<GovernanceAccess?>(null) : null,
        });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Contains($"<code>AuthorizeViewGovernance</code> {sentence}", html);
        Assert.DoesNotContain("bob", html);
    }

    [Fact]
    public async Task AFilteredGovernanceAccess_ShowsNoRecordOfARunOutsideIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Audit = GovernanceAccess.Only(ScopeAttributes.From([new("tenant", "globex")])) });
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Contains("No governance records for this run that you may see.", html);
        Assert.DoesNotContain("bob", html);
    }

    [Fact]
    public async Task TheAuditPages_ByTheSequenceOfTheLastRecord_WithNoRecordTwice()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");
        var audit = (IGovernanceAuditStore)host.Store;
        await audit.AppendGovernanceRecordsAsync(
            [.. Enumerable.Range(0, 120).Select(i => new GovernanceRecord
            {
                RecordId = Guid.NewGuid(),
                Kind = GovernanceRecordKind.RerunRequested,
                RunId = run,
                ActorKind = GovernanceActorKind.Operator,
                Actor = $"op-{i:D3}",
                Outcome = "Pending",
            })],
            DateTimeOffset.UtcNow);
        var all = await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = run, Limit = 500 });

        var first = await host.TextAsync($"{Page(run)}?tab=audit");
        var next = NextPage().Match(first);
        Assert.True(next.Success);
        var second = await host.TextAsync(next.Groups[1].Value.Replace("&amp;", "&", StringComparison.Ordinal));

        var seen = Sequences().Matches(first).Concat(Sequences().Matches(second)).Select(m => long.Parse(m.Groups[1].Value)).ToList();
        Assert.Equal(all.Select(r => r.Sequence), seen);
        Assert.DoesNotMatch(NextPage(), second);
        Assert.Contains("first records", second);
    }

    [Fact]
    public async Task APageOfExactly100Records_OffersNoLaterRecords_UntilARecordFollows()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");
        var stored = (await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = run, Limit = 500 })).Count;
        await AppendAsync(host, run, 100 - stored);

        var full = await host.TextAsync($"{Page(run)}?tab=audit");
        await AppendAsync(host, run, 1);
        var more = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Equal(100, Sequences().Matches(full).Count);
        Assert.DoesNotMatch(NextPage(), full);
        Assert.Equal(100, Sequences().Matches(more).Count);
        Assert.Matches(NextPage(), more);
    }

    [Fact]
    public async Task AStorePageOfAtMost100Records_StillOffersLaterRecords_WhenItIsFull()
    {
        var store = new InMemoryJobStore(StoreBounds.Default with { MaxMonitorPageSize = 100 });
        await using var host = await PageHost.StartAsync(new PageHostOptions { Store = store });
        var run = await ApprovedAsync(host, "bob");
        var stored = (await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = run, Limit = 100 })).Count;
        await AppendAsync(host, run, 150 - stored);

        var first = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Equal(100, Sequences().Matches(first).Count);
        Assert.Matches(NextPage(), first);
    }

    [Fact]
    public async Task ANameAtTheStoresTextLimit_IsMarked_AsMaybeCut()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");
        var limit = host.Store.Bounds.MaxGovernanceTextLength;
        await ((IGovernanceAuditStore)host.Store).AppendGovernanceRecordsAsync(
            [
                new GovernanceRecord
                {
                    RecordId = Guid.NewGuid(), Kind = GovernanceRecordKind.EffectDecision, RunId = run, ActorKind = GovernanceActorKind.Agent,
                    Actor = new string('a', limit - 1), Approver = new string('b', limit), Decision = GovernanceDecision.Allow,
                },
            ],
            DateTimeOffset.UtcNow);

        var html = await host.TextAsync($"{Page(run)}?tab=audit");

        Assert.Single(Regex.Matches(html, $">{limit}-character limit<"));
        Assert.Matches($"data-label=\"approver\"><span[^>]*>{new string('b', limit)}</span><div class=\"annotation ag-audit__cut\"", html);
    }

    [Fact]
    public void ALiftedControl_ReadsGreen_AndAnAppliedOneRed()
    {
        GovernanceRecord Change(string outcome) => new()
        {
            RecordId = Guid.NewGuid(), Kind = GovernanceRecordKind.ControlChange, ReasonCode = "Disable", Outcome = outcome, Resource = "run",
        };

        Assert.Equal(("red", "green"), (AgentAuditText.Tone(Change("Applied")), AgentAuditText.Tone(Change("Lifted"))));
    }

    [Fact]
    public async Task TheTabLinks_OfALaterAuditPage_ComeInTabOrder_AndOpenEachTabAtItsFirstPage()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await ApprovedAsync(host, "bob");

        var html = await host.TextAsync($"{Page(run)}?tab=audit&after=2");

        var tabs = TabLinks().Matches(html).Select(m => (Label: m.Groups[2].Value, Href: m.Groups[1].Value.Replace("&amp;", "&", StringComparison.Ordinal))).ToList();
        Assert.Equal(["Execution", "Timeline", "State", "Audit", "Controls", "Child"], tabs.Select(t => t.Label));
        Assert.Equal(
            [Page(run), $"{Page(run)}?tab=timeline", $"{Page(run)}?tab=state", $"{Page(run)}?tab=audit", $"{Page(run)}?tab=controls", $"{Page(run)}?tab=children"],
            tabs.Select(t => t.Href));
    }

    [Fact]
    public void ADetail_DecodesAsIndentedJson_AsText_OrNamesItsSizeWhenItIsNotText()
    {
        var json = AgentAuditText.Decode(Encoding.UTF8.GetBytes("""{"reason":"bob's approval","trace":["a"]}"""));
        var text = AgentAuditText.Decode(Encoding.UTF8.GetBytes("the order shipped"));
        var bytes = AgentAuditText.Decode([0xff, 0xfe, 0x00]);

        Assert.Equal(new AuditDetail("{\n  \"reason\": \"bob's approval\",\n  \"trace\": [\n    \"a\"\n  ]\n}".ReplaceLineEndings(), Json: true), json with { Text = json.Text.ReplaceLineEndings() });
        Assert.Equal(new AuditDetail("the order shipped", Json: false), text);
        Assert.Equal(new AuditDetail("3 bytes that are not UTF-8 text", Json: false), bytes);
    }

    [Theory]
    [InlineData(GovernanceRecordKind.EffectDecision, GovernanceDecision.Allow, "allowed", null, "issue-refund allowed")]
    [InlineData(GovernanceRecordKind.EffectDecision, GovernanceDecision.Deny, "approval-rejected", null, "issue-refund denied · approval-rejected")]
    [InlineData(GovernanceRecordKind.EffectDecision, GovernanceDecision.RequireApproval, "approval-required", null, "issue-refund sent for approval · approval-required")]
    [InlineData(GovernanceRecordKind.Outcome, null, null, "Succeeded", "issue-refund dispatched: succeeded")]
    [InlineData(GovernanceRecordKind.ControlChange, null, "Quarantine", "Applied", "Quarantine applied on tenant=acme")]
    [InlineData(GovernanceRecordKind.BudgetEvent, null, "budget-set", null, "budget event · budget-set")]
    public void EachKind_SaysWhatItRecords_InOneLine(GovernanceRecordKind kind, GovernanceDecision? decision, string? reasonCode, string? outcome, string what)
        => Assert.Equal(what, AgentAuditText.What(new GovernanceRecord
        {
            RecordId = Guid.NewGuid(),
            Kind = kind,
            Effect = "issue-refund",
            Decision = decision,
            ReasonCode = reasonCode,
            Outcome = outcome,
            Resource = "tenant=acme",
        }));

    private static async Task<Guid> ApprovedAsync(PageHost host, string approver)
    {
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var waiting = await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(run, waiting.Wait!.Approval!.ActionHash, approver));
        await host.DoneAsync(run);
        return run;
    }

    private static async Task AppendAsync(PageHost host, Guid run, int count) => await ((IGovernanceAuditStore)host.Store).AppendGovernanceRecordsAsync(
        [.. Enumerable.Range(0, count).Select(i => new GovernanceRecord
        {
            RecordId = Guid.NewGuid(),
            Kind = GovernanceRecordKind.RerunRequested,
            RunId = run,
            ActorKind = GovernanceActorKind.Operator,
            Actor = $"op-{i:D3}",
            Outcome = "Pending",
        })],
        DateTimeOffset.UtcNow);

    private static string WebUtilityDecode(string html) => System.Net.WebUtility.HtmlDecode(html);

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    [GeneratedRegex("data-label=\"recorded\"><time class=\"bw-time\" datetime=\"[^\"]*\" title=\"([^\"]*)\" aria-label=\"([^\"]*)\">")]
    private static partial Regex RecordedTimes();

    [GeneratedRegex("""data-label="approver"><span class="[^"]*\bag-audit__name\b[^"]*"[^>]*>([^<]*)</span>""")]
    private static partial Regex Approvers();

    [GeneratedRegex("""<td class="mono" data-label="seq">(\d+)</td>""")]
    private static partial Regex Sequences();

    [GeneratedRegex("""<a class="bw-tab[^"]*" href="([^"]*)"[^>]*>(\w+)""")]
    private static partial Regex TabLinks();

    [GeneratedRegex("""href="([^"]*after=\d+)">later records""")]
    private static partial Regex NextPage();
}
