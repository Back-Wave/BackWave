using System.Net;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunChildRunsTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    private static readonly ScopeAttributes Globex = ScopeAttributes.From([new("tenant", "globex")]);

    private const string Sel = "59b5b634-ffad-4e3a-878c-f7272a888c5c";

    private const string Cursor = "638700000000000000_0123456789abcdef0123456789abcdef";

    private static readonly Guid RunId = Guid.Parse("7f3c2a91-0000-4000-8000-000000000001");

    [Theory]
    [InlineData("tab=children")]
    [InlineData("tab=children&sel=" + Sel + "&after=" + Cursor)]
    public void TheChildRunsQuery_RoundTrips(string query)
        => Assert.Equal($"/backwave/agents/runs/{RunId:D}?{query}", AgentRunPageTimelineTests.Parse(query).Href("/backwave", RunId));

    [Theory]
    [InlineData("tab=children&sel=" + Sel + "&after=" + Cursor + "&system=1&steps=all&compress=0&itab=out", "tab=children&sel=" + Sel + "&after=" + Cursor)]
    [InlineData("tab=children&after=7", "tab=children")]
    [InlineData("tab=audit&after=" + Cursor, "tab=audit")]
    [InlineData("sel=" + Sel + "&after=" + Cursor, "sel=" + Sel)]
    public void TheChildRunsCursor_IsKeptOnlyOnTheChildRunsTab_WithTheSelection(string query, string kept)
        => Assert.Equal($"/backwave/agents/runs/{RunId:D}?{kept}", AgentRunPageTimelineTests.Parse(query).Href("/backwave", RunId));

    [Fact]
    public async Task TheChildRunsTab_ListsTheDirectChild_WithItsStatusAndALinkToItsPage_AndNoGrandchild()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var (root, child, grandchild) = await TreeAsync(host, Acme);

        var tab = await host.TextAsync($"{Page(root)}?tab=children");
        Assert.Equal([child], Listed(tab));
        Assert.Contains($"<a class=\"ag-child-link\" href=\"{Page(child)}\"><b class=\"mono\">page-parent v1</b></a>", tab);
        Assert.Matches(">Waiting</span>\\s*<span class=\"bw-badge bw-badge--amber\">Child run</span>", tab);
        Assert.DoesNotContain(grandchild.ToString("D"), tab);
        Assert.DoesNotContain(grandchild.ToString("N")[..8], tab);

        var childTab = await host.TextAsync($"{Page(child)}?tab=children");
        Assert.Equal([grandchild], Listed(childTab));
        Assert.Contains(">Signal</span>", childTab);
        Assert.Contains($"href=\"{Page(grandchild)}\"", childTab);

        var grandchildTab = await host.TextAsync($"{Page(grandchild)}?tab=children");
        Assert.Empty(Listed(grandchildTab));
        Assert.Contains("This run started no child runs.", grandchildTab);
    }

    [Fact]
    public async Task TheChildRunsTabLabel_CountsTheDirectChildren_OnEveryTabOfThePage()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var (root, _, _) = await TreeAsync(host, Acme);

        foreach (var query in (string[])["", "?tab=state", "?tab=controls", "?tab=children"])
        {
            var html = await host.TextAsync(Page(root) + query);
            Assert.Contains($"href=\"{Page(root)}?tab=children\"", html);
            Assert.Contains("Child runs<span class=\"bw-tab__count\">1</span>", html);
        }
    }

    [Fact]
    public async Task AChildStartedSecondsAgo_ReadsItsAgeInSeconds_AsTheRunsOwnAgeDoes()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var (root, _, _) = await TreeAsync(host, Acme);

        var tab = await host.TextAsync($"{Page(root)}?tab=children");
        Assert.Matches("<span class=\"annotation\">age</span><b class=\"mono\" data-bw-text>[0-9.]+ s</b>", tab);
        Assert.Matches("data-bw-text>[0-9.]+ s ago</span>", tab);
        Assert.DoesNotContain("just now", tab);
    }

    [Fact]
    public async Task ATenantScopedViewer_ListsAndCountsChildRunsOnlyWithinItsTenant()
    {
        var asked = new System.Collections.Concurrent.ConcurrentBag<ScopeAttributes>();
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            View = AgentViewAccess.Only(Acme),
            Gates = gates => gates.AuthorizeViewRuns = (request, _) =>
            {
                if (request is AgentOperatorRequest.ListRuns { Filter.ParentRunId: not null } list)
                {
                    asked.Add(list.Filter.Attributes);
                }
                return ValueTask.FromResult(true);
            },
        });
        var (acme, acmeChild, _) = await TreeAsync(host, Acme);
        var (globex, globexChild, _) = await TreeAsync(host, Globex);
        asked.Clear();

        var tab = await host.TextAsync($"{Page(acme)}?tab=children");
        Assert.Equal([acmeChild], Listed(tab));
        Assert.Contains("Child runs<span class=\"bw-tab__count\">1</span>", tab);
        Assert.DoesNotContain(globexChild.ToString("D"), tab);
        using var hidden = await host.Http.GetAsync($"{Page(globex)}?tab=children");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.NotEmpty(asked);
        Assert.All(asked, attributes => Assert.Equal(Acme, attributes));
    }

    [Fact]
    public async Task TheChildRunsTab_NamesTheGateAndListsNoChild_WhenTheGateDeniesListingRuns_WhileTheRestOfThePageShows()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeViewRuns = (request, _) => ValueTask.FromResult(request is not AgentOperatorRequest.ListRuns),
        });
        var root = await host.StartAsync<PageTreeAgent>(Acme, subject: "Onboard Contoso");
        var child = (await host.UntilAsync(root, r => r.Wait?.Reason == AgentWaitReason.Child)).Wait!.ChildRunId!.Value;

        var tab = await host.TextAsync($"{Page(root)}?tab=children");
        Assert.Contains("Onboard Contoso", tab);
        Assert.Contains("This tab shows no child runs.", tab);
        Assert.Contains("<code>AuthorizeViewRuns</code> denied you the list of this run's child runs.", tab);
        Assert.Empty(Listed(tab));
        Assert.DoesNotContain("<span class=\"bw-tab__count\">", tab);
        Assert.Contains(">Child runs<span class=\"bw-tab__ink\"></span></a>", tab);
        Assert.DoesNotContain("<table class=\"ptable ag-children\"", tab);
        Assert.Contains($"href=\"{Page(child)}\">Open child run</a>", tab);
    }

    [Fact]
    public async Task ThePage_ListsChildRuns_OnlyOnTheChildRunsTab_AndCountsThemOncePerRender()
    {
        var lists = 0;
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeViewRuns = (request, _) =>
            {
                if (request is AgentOperatorRequest.ListRuns)
                {
                    Interlocked.Increment(ref lists);
                }
                return ValueTask.FromResult(true);
            },
        });
        var (root, _, _) = await TreeAsync(host, Acme);

        foreach (var (query, asked) in ((string, int)[])[("", 1), ("?tab=state", 1), ("?tab=controls", 1), ("?tab=children", 2)])
        {
            Volatile.Write(ref lists, 0);
            await host.TextAsync(Page(root) + query);
            Assert.Equal((query, asked), (query, Volatile.Read(ref lists)));
        }
    }

    [Fact]
    public async Task TheSecondPageOfChildRuns_HoldsEveryChildThatTheFirstDoesNot_AndHasNoOlderLink()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var root = await host.StartAsync<PageBroodAgent>(Acme);
        await host.DoneAsync(root);
        var children = (await host.Monitor.ListRunsAsync(new AgentRunListQuery { Filter = new AgentRunFilter { ParentRunId = root }, Limit = 200 }))
            .Runs.Select(r => r.RunId).ToHashSet();
        Assert.Equal(PageBroodAgent.Children, children.Count);

        var first = await host.TextAsync($"{Page(root)}?tab=children");
        Assert.Contains($"Child runs<span class=\"bw-tab__count\">{PageBroodAgent.Children}</span>", first);
        var firstIds = Listed(first);
        Assert.Equal(50, firstIds.Count);
        var older = OlderLink().Match(first);
        Assert.True(older.Success, "the first page links to the older children");

        var second = await host.TextAsync(older.Groups[1].Value);
        var secondIds = Listed(second);
        Assert.Single(secondIds);
        Assert.Empty(secondIds.Intersect(firstIds));
        Assert.Equal(children, [.. firstIds, .. secondIds]);
        Assert.False(OlderLink().IsMatch(second), "the last page has no older link");
        Assert.Contains($"href=\"{Page(root)}?tab=children\">Newest</a>", second);
    }

    private static async Task<(Guid Root, Guid Child, Guid Grandchild)> TreeAsync(PageHost host, ScopeAttributes attributes)
    {
        var root = await host.StartAsync<PageTreeAgent>(attributes);
        var child = (await host.UntilAsync(root, r => r.Wait?.Reason == AgentWaitReason.Child)).Wait!.ChildRunId!.Value;
        var grandchild = (await host.UntilAsync(child, r => r.Wait?.Reason == AgentWaitReason.Child)).Wait!.ChildRunId!.Value;
        await host.UntilAsync(grandchild, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await UntilSummaryRefreshedAsync(host, root, child, AgentRunStatus.Waiting);
        await UntilSummaryRefreshedAsync(host, child, grandchild, AgentRunStatus.Waiting);
        return (root, child, grandchild);
    }

    private static async Task UntilSummaryRefreshedAsync(PageHost host, Guid parent, Guid child, AgentRunStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var query = new AgentRunListQuery { Filter = new AgentRunFilter { ParentRunId = parent } };
        while ((await host.Monitor.ListRunsAsync(query, timeout.Token)).Runs.SingleOrDefault(r => r.RunId == child)?.Status != status)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private static List<Guid> Listed(string html) => [.. ChildLink().Matches(html).Select(m => Guid.Parse(m.Groups[1].Value))];

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    [GeneratedRegex("<a class=\"ag-child-link\" href=\"/backwave/agents/runs/([0-9a-f-]{36})\"")]
    private static partial Regex ChildLink();

    [GeneratedRegex("<a class=\"bw-btn bw-btn--sm\" href=\"([^\"]+)\" rel=\"next\">Older</a>")]
    private static partial Regex OlderLink();
}
