using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunPageShapeTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    private static IReadOnlyList<(string Node, string Decision)> Steps(string page)
        => [.. StepRow().Matches(page).Select(m => (m.Groups[1].Value, Tags().Replace(m.Groups[2].Value, "")))];

    [Fact]
    public async Task ALoopingRun_ShowsEachPassAsAVisitOfItsNode_InTheGraphAndTheSteps()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Agents = a => a.Add<PageLoopAgent>(o => o.Json(PageJson.Default)) });
        var run = await host.StartAsync<PageLoopAgent>(Acme);
        Assert.Equal(AgentRunStatus.Completed, (await host.DoneAsync(run)).Status);

        var page = await host.TextAsync(Page(run));

        Assert.Equal(
            [("Body", "Continue → Body"), ("Body", "Continue → Body"), ("Body", "Continue → Body"), ("Body", "Continue → Done"), ("Done", "Complete: ended the run")],
            Steps(page));
        Assert.Contains("<b>Body</b><small>4 visits</small></span><span class=\"ag-g-node__count\">×4</span>", page);
        Assert.Contains("<b>Done</b><small>1 visit</small>", page);
    }

    private static async Task<(Guid Run, string Reason)> RefusedRunAsync(InMemoryJobStore store)
    {
        Guid run;
        await using (var v1 = await PageHost.StartAsync(new PageHostOptions { Store = store, Agents = a => a.Add<PageShiftV1>(o => o.Json(PageJson.Default)) }))
        {
            run = await v1.StartAsync<PageShiftV1>(Acme);
            await v1.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        }
        await using var v2 = await PageHost.StartAsync(new PageHostOptions { Store = store, Agents = a => a.Add<PageShiftV2>(o => o.Json(PageJson.Default)) });
        Assert.Equal(AgentSignalResult.Posted, await v2.Agents.SignalAsync(run, new Go("bob"), "go-1"));
        var ended = await v2.DoneAsync(run);
        Assert.Equal(AgentRunStatus.Failed, ended.Status);
        return (run, ended.FailureReason!);
    }

    [Fact]
    public async Task ARunRoutedToANodeTheDeployedVersionLacks_ShowsWhereItStarted_AndThatTheNodeWasRefused_NotThatItFailedTheRun()
    {
        var store = new InMemoryJobStore();
        var (run, reason) = await RefusedRunAsync(store);
        await using var v2 = await PageHost.StartAsync(new PageHostOptions { Store = store, Agents = a => a.Add<PageShiftV2>(o => o.Json(PageJson.Default)) });

        var page = await v2.TextAsync(Page(run));

        Assert.Equal([("Ask", "Suspend for signal go, no timeout"), ("Ask", $"Refused: {reason}")], Steps(page));
        Assert.Contains("<b>Ask</b><small>refused</small>", page);
        Assert.DoesNotContain("<b>Confirm</b>", page);
        Assert.Contains("not visited: <span>Confirm</span>", page);
        Assert.Contains("<b>Ask</b> did not run: the agent on the host that took this step has no node by that name.", page);
        Assert.DoesNotContain("decided to fail the run", page);
        Assert.Contains("Refused: node missing", page);
        Assert.Contains("No state change: the node did not run.", page);
    }

    [Fact]
    public async Task ARefusedNode_StillShowsAsRefused_AfterAFurtherDeployRaisedTheVersion()
    {
        var store = new InMemoryJobStore();
        var (run, reason) = await RefusedRunAsync(store);
        await using var v3 = await PageHost.StartAsync(new PageHostOptions { Store = store, Agents = a => a.Add<PageShiftV3>(o => o.Json(PageJson.Default)) });

        var page = await v3.TextAsync(Page(run));

        Assert.Equal([("Ask", "Suspend for signal go, no timeout"), ("Ask", $"Refused: {reason}")], Steps(page));
        Assert.Contains("<b>Ask</b> did not run: the agent on the host that took this step has no node by that name.", page);
        Assert.DoesNotContain("decided to fail the run", page);
    }

    [Fact]
    public async Task ANodeThatRanWhileACancelLanded_SaysItRanAndItsResultWasNotKept_AndEveryViewShowsItCancelled()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageStubbornAgent>(Acme);
        await PageStubbornAgent.Of(PageStubbornAgent.Entered, run).Task.WaitAsync(TimeSpan.FromSeconds(30));
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "wrong ticket",
        });
        await PageStubbornAgent.Of(PageStubbornAgent.Stopped, run).Task.WaitAsync(TimeSpan.FromSeconds(30));
        PageStubbornAgent.Of(PageStubbornAgent.Gates, run).SetResult();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.DoneAsync(run)).Status);
        var work = await host.SlotAsync(run, s => s.Node == "Work");
        Assert.True(work.Decision is AgentSlotDecision.End { NodeRan: true }, $"{work.Decision}");

        var page = await host.TextAsync($"{Page(run)}?sel={work.ExecutionId:D}");
        var timeline = await host.TextAsync($"{Page(run)}?tab=timeline&sel={work.ExecutionId:D}");

        const string NotKept = "the node ran, but the run was cancelled, so its result was not kept";
        Assert.Equal([("Work", "ran, but the run was cancelled, so its result was not kept")], Steps(page));
        Assert.Contains($"No state change: {NotKept}.", page);
        Assert.Contains($"No state out: {NotKept}.", await host.TextAsync($"{Page(run)}?sel={work.ExecutionId:D}&itab=out"));
        Assert.DoesNotContain("committed no state", page);
        Assert.Contains("<a title=\"Work\" class=\"ag-g-node ag-g-node--navy ", page);
        Assert.Matches("<span class=\"ag-tone-dot ag-tone-dot--navy\"></span>\\s*<a class=\"ag-tl-sel\"[^>]*><b>Work</b>", timeline);
    }

    [Fact]
    public async Task ANodeCancelledBeforeItRan_IsCancelledInTheGraph_AndSaysItNeverRan()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageLaterAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Delay);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "not needed",
        });
        Assert.Equal(AgentRunStatus.Cancelled, (await host.DoneAsync(run)).Status);
        var send = await host.SlotAsync(run, s => s.Node == "Send");
        Assert.Equal((AgentSlotStatus.Cancelled, 0), (send.Status, send.Attempts));

        var page = await host.TextAsync(Page(run));

        Assert.Contains("<a title=\"Send\" class=\"ag-g-node ag-g-node--navy ", page);
        Assert.Contains("<b>Send</b><small>cancelled<br />before it ran</small>", page);

        var clicked = await host.TextAsync($"{Page(run)}?node=node:Send");
        Assert.Contains($"<span class=\"mono ag-id\" title=\"{send.ExecutionId:D}\">exec {send.ExecutionId:D}</span>", clicked);
    }

    [Fact]
    public async Task ADrainThatEndedTheRunBeforeANodeRan_ShowsInTheGraph_AsTheStepListShowsIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageLaterAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Delay);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Drain, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "shutting down",
        });
        Assert.Equal(AgentRunStatus.Drained, (await host.DoneAsync(run)).Status);
        var send = await host.SlotAsync(run, s => s.Node == "Send");
        Assert.IsType<AgentSlotDecision.End>(send.Decision);

        var page = await host.TextAsync(Page(run));

        Assert.Contains("<a title=\"Send\" class=\"ag-g-node ag-g-node--navy ", page);
        Assert.Contains("<b>Send</b><small>drained<br />before it ran</small>", page);
        Assert.Matches("<span class=\"ag-tone-dot ag-tone-dot--navy\"></span>\\s*<a class=\"ag-tl-sel\"[^>]*><b>Send</b>", await host.TextAsync($"{Page(run)}?system=1&tab=timeline"));
        Assert.DoesNotContain("system=1", NodeHref(page, "Send"));
        Assert.Contains($"title=\"{send.ExecutionId:D}\">exec {send.ExecutionId:D}</span>", await host.TextAsync(NodeHref(page, "Send")));
    }

    [Fact]
    public async Task ANodeDrainedOnItsSecondVisit_ReadsItsVisitAndTheDrain_AndItsClickShowsTheDrainWithoutTurningOnSystemSlots()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Agents = a => a.Add<PageAgainAgent>(o => o.Json(PageJson.Default)) });
        var run = await host.StartAsync<PageAgainAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Delay);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Drain, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "shutting down",
        });
        Assert.Equal(AgentRunStatus.Drained, (await host.DoneAsync(run)).Status);
        var drained = await host.SlotAsync(run, s => s.Decision is AgentSlotDecision.End);

        var page = await host.TextAsync(Page(run));
        Assert.Contains("<b>Watch</b><small>1 visit,<br />then drained</small>", page);
        Assert.Contains("aria-label=\"Watch, stopped, 1 visit, then drained\"", page);
        Assert.DoesNotContain($"exec {drained.ExecutionId:D}", page);

        var click = NodeHref(page, "Watch");
        Assert.DoesNotContain("system=1", click);
        var clicked = await host.TextAsync(click);
        Assert.Contains($"title=\"{drained.ExecutionId:D}\">exec {drained.ExecutionId:D}</span>", clicked);
        Assert.Contains("aria-label=\"Watch, stopped, 1 visit, then drained, showing its visits\"", clicked);

        var cleared = await host.TextAsync(NodeHref(clicked, "Watch"));
        Assert.DoesNotContain("system=1", NodeHref(clicked, "Watch"));
        Assert.Contains("aria-checked=\"false\"><span class=\"bw-switch__track \"></span>system slots", cleared);
    }

    private static string NodeHref(string page, string node)
        => System.Net.WebUtility.HtmlDecode(Regex.Match(page, $"<a title=\"{node}\"[^>]*href=\"([^\"]*)\"").Groups[1].Value);

    [Fact]
    public async Task ALimitThatEndedTheRun_ShowsInTheGraph_AsAFailureOfTheNodeItStopped()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageLimitAgent>(Acme);
        Assert.StartsWith("LimitExceeded", (await host.DoneAsync(run)).FailureReason);
        var ended = await host.SlotAsync(run, s => s.Decision is AgentSlotDecision.End);

        var page = await host.TextAsync(Page(run));

        Assert.Contains($"<a title=\"{ended.Node}\" class=\"ag-g-node ag-g-node--red ", page);
        Assert.Contains($"title=\"{ended.ExecutionId:D}\">exec {ended.ExecutionId:D}</span>", await host.TextAsync(NodeHref(page, ended.Node!)));
    }

    [Fact]
    public async Task ALongScopeAttribute_WrapsInFullInTheHeader_SoNoKeyboardOrPointerIsNeededToReadIt()
    {
        const string Value = "a-tenant-name-long-enough-to-run-past-the-header-cell-0123456789";
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", Value)]));
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var page = await host.TextAsync(Page(run));

        Assert.Contains($"<span class=\"ag-chip mono\">tenant={Value}</span>", page);
        var assembly = typeof(BackWave.Dashboard.BackWaveDashboardOptions).Assembly;
        using var css = new StreamReader(assembly.GetManifestResourceStream(
            assembly.GetManifestResourceNames().Single(n => n.EndsWith("agent-runs.css", StringComparison.Ordinal)))!);
        var rule = FactsChip().Match(await css.ReadToEndAsync()).Groups[1].Value;
        Assert.Contains("white-space: normal", rule);
        Assert.Contains("overflow-wrap: anywhere", rule);
        Assert.DoesNotContain("ellipsis", rule);
    }

    [GeneratedRegex(@"\.ag-facts \.ag-chip \{([^}]*)\}")]
    private static partial Regex FactsChip();

    [GeneratedRegex("""<span class="ag-st__name"><b>([^<]+)</b></span>\s*<span class="ag-st__dec"[^>]*>(.*?)</span>\s*<span class="ag-st__took""", RegexOptions.Singleline)]
    private static partial Regex StepRow();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();
}

public sealed class PageLoopAgent : IAgent<PageState>
{
    public const int Passes = 3;

    private const string Loop = "body";

    public static AgentDefinition Definition { get; } = new AgentDefinition<PageState>(
        "page-loop", 1, "Body",
        new Dictionary<string, AgentNode<PageState>>(StringComparer.Ordinal)
        {
            ["Body"] = (_, state, context) =>
            {
                var pass = context.Cursor.PassOf(Loop);
                NodeResult<PageState> next = pass == Passes
                    ? new NodeResult<PageState>.Continue("Done", state) { Cursor = context.Cursor.Without(Loop) }
                    : new NodeResult<PageState>.Continue("Body", state with { Found = [.. state.Found, $"pass {pass}"] }) { Cursor = context.Cursor.With(Loop, pass + 1) };
                return ValueTask.FromResult(next);
            },
            ["Done"] = (_, state, _) => ValueTask.FromResult<NodeResult<PageState>>(new NodeResult<PageState>.Complete(state)),
        });
}

[Agent("page-again")]
public sealed partial class PageAgainAgent
{
    [AgentNode(Start = true)]
    public NodeResult<PageState> Watch(PageState state) => Delay(TimeSpan.FromDays(1), Next.Watch(state));
}

public sealed class PageShiftV1 : IAgent<PageState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<PageState>(
        "page-shift", 1, "Ask",
        new Dictionary<string, AgentNode<PageState>>(StringComparer.Ordinal)
        {
            ["Ask"] = (_, state, context) => ValueTask.FromResult<NodeResult<PageState>>(context.Signal<Go>() is null
                ? NodeResult<PageState>.Suspend.For<Go>(state)
                : new NodeResult<PageState>.Complete(state)),
        });
}

public sealed class PageShiftV2 : IAgent<PageState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<PageState>(
        "page-shift", 2, "Confirm",
        new Dictionary<string, AgentNode<PageState>>(StringComparer.Ordinal)
        {
            ["Confirm"] = (_, state, _) => ValueTask.FromResult<NodeResult<PageState>>(new NodeResult<PageState>.Complete(state)),
        });
}

public sealed class PageShiftV3 : IAgent<PageState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<PageState>(
        "page-shift", 3, "Confirm",
        new Dictionary<string, AgentNode<PageState>>(StringComparer.Ordinal)
        {
            ["Confirm"] = (_, state, _) => ValueTask.FromResult<NodeResult<PageState>>(new NodeResult<PageState>.Complete(state)),
        });
}
