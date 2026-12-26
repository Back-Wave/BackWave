using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunPageTimelineTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    private static readonly Guid RunId = Guid.Parse("7f3c2a91-0000-4000-8000-000000000001");

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    internal static AgentRunQuery Parse(string query)
    {
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        return AgentRunQuery.Parse(key => pairs.GetValueOrDefault(key));
    }

    [Theory]
    [InlineData("tab=timeline")]
    [InlineData("tab=timeline&compress=0")]
    [InlineData("tab=timeline&sel=59b5b634-ffad-4e3a-878c-f7272a888c5c&system=1&steps=all&compress=0")]
    [InlineData("sel=59b5b634-ffad-4e3a-878c-f7272a888c5c&system=1")]
    [InlineData("tab=state")]
    public void TheTimelineQuery_RoundTrips(string query)
    {
        var parsed = Parse(query);

        Assert.Equal($"/backwave/agents/runs/{RunId:D}?{query}", parsed.Href("/backwave", RunId));
    }

    [Fact]
    public void CompressIsOnByDefault_AndOnlyCompress0TurnsItOff()
    {
        Assert.True(Parse("tab=timeline").Compress);
        Assert.True(Parse("tab=timeline&compress=1").Compress);
        Assert.False(Parse("tab=timeline&compress=0").Compress);
        Assert.Equal(AgentRunTab.Timeline, Parse("tab=timeline").Tab);
        Assert.Equal($"/backwave/agents/runs/{RunId:D}?tab=timeline", Parse("tab=timeline&compress=1").Href("/backwave", RunId));
    }

    [Fact]
    public async Task TheTimelineTab_ShowsTheTrace_AndTheInspector_OnTheSameExecutionAsTheExecutionTab()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);
        var right = await host.SlotAsync(run, s => s.Branch == "right");

        var timeline = await host.TextAsync($"{Page(run)}?tab=timeline&sel={right.ExecutionId:D}");
        Assert.Contains("<span class=\"bw-card__title\">Trace</span>", timeline);
        Assert.Contains("compress idle waits", timeline);
        Assert.Equal(right.ExecutionId, Inspected(timeline));
        Assert.Equal(right.ExecutionId, Assert.Single(SelectedRows().Matches(timeline)).Groups[1].Value is var id ? Guid.Parse(id) : default);
        Assert.Contains("2 branches → join Merge", timeline);
        Assert.Contains("ag-tl-bar ag-tl-bar--red", timeline);

        var execution = await host.TextAsync($"{Page(run)}?sel={right.ExecutionId:D}");
        Assert.Equal(Inspected(execution), Inspected(timeline));

        var bare = await host.TextAsync($"{Page(run)}?tab=timeline");
        Assert.Equal(Inspected(await host.TextAsync(Page(run))), Inspected(bare));
    }

    [Fact]
    public async Task TheTabLinks_KeepTheSelectionOnEveryTab_AndOnlyTheOtherParametersEachTabReads()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);
        var sel = (await host.SlotAsync(run, s => s.Node == "Merge")).ExecutionId;

        var timeline = await host.TextAsync($"{Page(run)}?tab=timeline&sel={sel:D}&system=1&steps=all&compress=0");
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?sel={sel:D}&system=1&steps=all\">Execution</a>", timeline);
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?tab=state&sel={sel:D}\">State</a>", timeline);
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?tab=controls&sel={sel:D}\">Controls</a>", timeline);
        Assert.Contains($"href=\"{Page(run)}?tab=timeline&sel={sel:D}&system=1&steps=all\" role=\"switch\" aria-checked=\"false\"", timeline);

        var execution = await host.TextAsync($"{Page(run)}?sel={sel:D}&system=1");
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?tab=timeline&sel={sel:D}&system=1\">Timeline</a>", execution);

        var state = await host.TextAsync($"{Page(run)}?tab=state&sel={sel:D}");
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?sel={sel:D}\">Execution</a>", state);
        Assert.Contains($"<a class=\"bw-tab \" href=\"{Page(run)}?tab=timeline&sel={sel:D}\">Timeline</a>", state);
    }

    [Theory]
    [InlineData("", "compress=0", "after=5")]
    [InlineData("tab=timeline&", "node=", "segment=", "after=5")]
    [InlineData("tab=state&", "node=", "itab=", "compress=0", "after=5")]
    public async Task EveryLinkOnTheRunPage_DropsTheParametersItsTabDoesNotRead(string tab, params string[] dropped)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);
        var merge = await host.SlotAsync(run, s => s.Node == "Merge");

        var html = await host.TextAsync(
            $"{Page(run)}?{tab}sel={merge.ExecutionId:D}&node=node:Merge&itab=in&segment={merge.Segment:D}&compress=0&after=5");

        var links = Regex.Matches(html, $"href=\"{Regex.Escape(Page(run))}\\?([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(links);
        Assert.All(links, query => Assert.DoesNotContain(dropped, query.Contains));
    }

    [Fact]
    public async Task AnActionPostedFromTheTimelineTab_RedirectsBackToTheTimelineTab_WithItsSelectionAndCompressSwitch()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var sel = (await host.SlotAsync(run, s => s.Node == "Ask" && s.Decision is AgentSlotDecision.Suspend)).ExecutionId;
        var form = await host.FormAsync($"{Page(run)}?tab=timeline&sel={sel:D}&compress=0", $"{Page(run)}/quarantine");

        using var posted = await host.PostFormAsync(form, ("scope", "run"), ("reason", "looks wrong"));

        Assert.Equal(
            $"SeeOther {Page(run)}?notice=applied&tab=timeline&sel={sel:D}&compress=0",
            $"{posted.StatusCode} {posted.Headers.Location?.OriginalString}");
    }

    [Fact]
    public async Task AFanOutBranch_ThatDelaysOrWaitsForASignal_FailsItsLane_SoOnlyAHoldEverWaitsInALane()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageLaneWaitAgent>(Acme);
        await host.DoneAsync(run);

        var nap = await host.SlotAsync(run, s => s.Branch == "nap");
        var ask = await host.SlotAsync(run, s => s.Branch == "ask");

        Assert.Equal(
            ("Node 'Nap' ran as a fan-out branch and returned Delay. A branch node must complete or fail.",
                "Node 'Ask' ran as a fan-out branch and returned Suspend. A branch node must complete or fail."),
            (Assert.IsType<AgentSlotDecision.Fail>(nap.Decision).Reason, Assert.IsType<AgentSlotDecision.Fail>(ask.Decision).Reason));
    }

    [Fact]
    public async Task ADeniedView_StaysDenied_OnTheTimelineTab()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Gates = gates => gates.AuthorizeViewRuns = null });
        var run = await host.StartAsync<PageFanAgent>(Acme, subject: "Tariff brief");
        await host.DoneAsync(run);

        var html = await host.TextAsync($"{Page(run)}?tab=timeline");
        Assert.Contains("This page shows no run data.", html);
        Assert.DoesNotContain("<span class=\"bw-card__title\">Trace</span>", html);
        Assert.DoesNotContain("Tariff brief", html);
        Assert.DoesNotContain("<div class=\"ag-tl-row", html);
    }

    [Fact]
    public async Task SensitivePanels_StayHidden_OnTheTimelineTab()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Sensitive = false, Approve = false });
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);

        var merge = await host.SlotAsync(run, s => s.Node == "Merge");
        var states = await host.TextAsync($"{Page(run)}?tab=timeline&sel={merge.ExecutionId:D}");
        Assert.Contains("Hidden: state needs", states);
        Assert.DoesNotContain("right found tariffs", states);

        var right = await host.SlotAsync(run, s => s.Branch == "right");
        var attempts = await host.TextAsync($"{Page(run)}?tab=timeline&sel={right.ExecutionId:D}&itab=attempts");
        Assert.Contains("Failure details are hidden", attempts);
        Assert.DoesNotContain(PageFanAgent.FirstFailure, attempts);
    }

    [Fact]
    public async Task ARolledOverRun_ShowsEverySegment_WithADividerAtEachBoundary()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRollAgent>(Acme);
        var segments = (await host.DoneAsync(run)).Segments;
        Assert.True(segments.Count > 1);

        var html = await host.TextAsync($"{Page(run)}?tab=timeline");
        for (var i = 0; i < segments.Count; i++)
        {
            Assert.Contains($"segment {i + 1} of {segments.Count} · workflow {AgentRunText.Short(segments[i])}", html);
        }
    }

    [Fact]
    public async Task WithNoJobHistory_ThePageSaysStartTimesAreUnknown_AndDrawsWhenEachStepEnded()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Store = new InMemoryJobStore(historyPolicy: JobHistoryPolicy.Off) });
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);

        var html = await host.TextAsync($"{Page(run)}?tab=timeline");
        Assert.Contains("Start times are unknown: this host records no job history", html);
        Assert.Contains("class=\"ag-tl-tick", html);
        Assert.Matches("title=\"Look \\[left\\] · Complete · start time unknown · ended \\d\\d:\\d\\d:\\d\\dZ", html);
        Assert.DoesNotContain("class=\"ag-tl-bar ag-tl-bar--", html);
    }

    [Fact]
    public async Task ARunBarAtItsMinimumWidth_ShowsOverTheWaitItTouches_AndEveryMarkStaysInsideItsTrack()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);

        var html = await host.TextAsync($"{Page(run)}?tab=timeline");
        var tracks = Tracks().Matches(html).Select(m => m.Groups[1].Value).ToList();
        var mixed = tracks.Where(t => t.Contains("ag-tl-wait") && t.Contains("class=\"ag-tl-bar ag-tl-bar--")).ToList();
        Assert.NotEmpty(mixed);
        foreach (var track in mixed)
        {
            Assert.True(track.LastIndexOf("ag-tl-wait", StringComparison.Ordinal) < track.IndexOf("class=\"ag-tl-bar ag-tl-bar--", StringComparison.Ordinal), track);
        }
        var marks = ClampedMarks().Matches(string.Concat(tracks)).Select(m => m.Value).ToList();
        Assert.Contains(marks, m => m.StartsWith("<span class=\"ag-tl-span", StringComparison.Ordinal));
        foreach (var mark in marks)
        {
            Assert.Contains("style=\"--l:", mark);
        }
    }

    private static Guid Inspected(string html) => Guid.Parse(InspectedExecution().Match(html).Groups[1].Value);

    [GeneratedRegex("<span class=\"ag-tl-track\">(.*?)</span>\\s*</div>", RegexOptions.Singleline)]
    private static partial Regex Tracks();

    [GeneratedRegex("<span class=\"ag-tl-(?:q|span|bar ag-tl-bar--)[^>]*>")]
    private static partial Regex ClampedMarks();

    [GeneratedRegex("<span class=\"mono ag-id\" title=\"([0-9a-f-]{36})\">exec ")]
    private static partial Regex InspectedExecution();

    [GeneratedRegex("<div class=\"ag-tl-row ag-tl-row--step ag-is-sel\"[^>]*>.*?href=\"[^\"]*sel=([0-9a-f-]{36})", RegexOptions.Singleline)]
    private static partial Regex SelectedRows();
}
