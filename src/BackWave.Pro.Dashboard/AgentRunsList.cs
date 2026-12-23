using System.Globalization;
using BackWave.Pro.Agents;
using BackWave.Storage;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

// A runs-list tab maps to exactly one AgentRunFilter. There is no "Ended" tab: a filter takes one status, so an
// Ended tab would merge four keyset lists in memory, and run ids compare in the store's own order on some stores,
// so that merge could repeat or skip runs that started in the same tick.
internal enum AgentRunsTab
{
    Attention,

    All,

    Running,

    Waiting,

    Completed,

    Failed,

    Cancelled,

    Drained,
}

internal sealed record AgentRunsTabInfo(AgentRunsTab Tab, string Code, string Label, AgentRunFilter Filter);

internal static class AgentRunsTabs
{
    public static IReadOnlyList<AgentRunsTabInfo> All { get; } =
    [
        new(AgentRunsTab.Attention, "attention", "Needs attention", new() { NeedsAttention = true }),
        new(AgentRunsTab.All, "all", "All", new()),
        new(AgentRunsTab.Running, "running", "Running", new() { Status = AgentRunStatus.Running }),
        new(AgentRunsTab.Waiting, "waiting", "Waiting", new() { Status = AgentRunStatus.Waiting }),
        new(AgentRunsTab.Completed, "completed", "Completed", new() { Status = AgentRunStatus.Completed }),
        new(AgentRunsTab.Failed, "failed", "Failed", new() { Status = AgentRunStatus.Failed }),
        new(AgentRunsTab.Cancelled, "cancelled", "Cancelled", new() { Status = AgentRunStatus.Cancelled }),
        new(AgentRunsTab.Drained, "drained", "Drained", new() { Status = AgentRunStatus.Drained }),
    ];

    public static AgentRunsTabInfo Of(AgentRunsTab tab) => All[(int)tab];

    public static AgentRunsTab Parse(string? code) => All.FirstOrDefault(t => t.Code == code)?.Tab ?? AgentRunsTab.Attention;
}

/// <summary>The runs list's query string. Parsing is total: a malformed value selects its default.</summary>
internal sealed record AgentRunsQuery(AgentRunsTab Tab, string? Agent, string? Attr, AgentRunCursor? After)
{
    public static AgentRunsQuery Parse(Func<string, string?> get)
    {
        AgentRunCursor? after = null;
        if (long.TryParse(get("at"), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && Guid.TryParse(get("after"), out var runId))
        {
            after = new AgentRunCursor(new DateTimeOffset(ticks, TimeSpan.Zero), runId);
        }
        return new(AgentRunsTabs.Parse(get("tab")), Text(get("agent")) is { } agent && !agent.Contains('\0') ? agent : null, Text(get("attr")), after);
    }

    public static string ListPath(string basePath) => $"{basePath}/agents/runs";

    /// <summary>The query's fields with a value, in query-string order: what a form carries to come back to this view.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields()
    {
        var fields = new List<KeyValuePair<string, string>>();
        if (Tab != AgentRunsTab.Attention)
        {
            fields.Add(KeyValuePair.Create("tab", AgentRunsTabs.Of(Tab).Code));
        }
        if (Agent is { } agent)
        {
            fields.Add(KeyValuePair.Create("agent", agent));
        }
        if (Attr is { } attr)
        {
            fields.Add(KeyValuePair.Create("attr", attr));
        }
        if (After is { } after)
        {
            fields.Add(KeyValuePair.Create("at", after.StartedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)));
            fields.Add(KeyValuePair.Create("after", after.RunId.ToString("D")));
        }
        return fields;
    }

    public string Href(string basePath, string? notice = null)
    {
        var pairs = Fields().Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}").ToList();
        if (notice is not null)
        {
            pairs.Add($"notice={notice}");
        }
        return ListPath(basePath) + (pairs.Count == 0 ? "" : "?" + string.Join("&", pairs));
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Which runs the list reads, from the typed filter and the viewer's own filter.</summary>
internal abstract record RunsScope
{
    private RunsScope()
    {
    }

    /// <summary>The runs of <paramref name="Agent"/> (or every agent) that carry every one of <paramref name="Attributes"/>.</summary>
    public sealed record Listed(string? Agent, ScopeAttributes Attributes) : RunsScope
    {
        public AgentRunFilter Filter(AgentRunFilter of) => of with { Agent = Agent, Attributes = Attributes };
    }

    /// <summary>No visible run can match: a typed attribute gives a key of the viewer's filter another value.</summary>
    public sealed record Outside(string Why) : RunsScope;

    /// <summary>The attribute text does not parse.</summary>
    public sealed record Unparsed(string Why) : RunsScope;

    public static RunsScope Of(string? agent, string? attr, ScopeAttributes view)
    {
        var scope = view;
        foreach (var part in (attr ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.IndexOf('=', StringComparison.Ordinal);
            if (split <= 0)
            {
                return new Unparsed($"“{part}” is not a key=value pair. Type attributes as tenant=acme, region=eu.");
            }
            var (key, value) = (part[..split].Trim(), part[(split + 1)..].Trim());
            if (view.TryGetValue(key, out var mine) && mine != value)
            {
                return new Outside($"{key}={value} is outside your view, so the list shows no runs. You see only runs with {key}={mine}.");
            }
            if (scope.TryGetValue(key, out var typed))
            {
                if (typed != value)
                {
                    return new Outside($"A run has one value of {key}, so {key}={typed} and {key}={value} match no run.");
                }
                continue;
            }
            try
            {
                scope = scope.With(key, value);
            }
            catch (ArgumentException e)
            {
                return new Unparsed(e.Message.Split(" (Parameter", 2)[0]);
            }
        }
        return new Listed(agent, scope);
    }
}

internal sealed record AgentRunsCounts(IReadOnlyDictionary<AgentRunsTab, AgentRunCount> Tabs, IReadOnlyDictionary<AgentWaitReason, AgentRunCount> Waits)
{
    public static IReadOnlyList<AgentWaitReason> Held { get; } = [AgentWaitReason.Quarantined, AgentWaitReason.Paused, AgentWaitReason.BudgetExhausted];

    public static IReadOnlyList<AgentWaitReason> Counted { get; } = [AgentWaitReason.Approval, .. Held];

    public static AgentRunsCounts Zero { get; } = new(
        AgentRunsTabs.All.ToDictionary(t => t.Tab, _ => new AgentRunCount(0, false)),
        Counted.ToDictionary(r => r, _ => new AgentRunCount(0, false)));

    public static string Text(AgentRunCount count) => count.Count.ToString("N0", CultureInfo.InvariantCulture) + (count.AtLeast ? "+" : "");
}

internal sealed record StatCard(string Label, string Value, string Sub, bool Red, AgentRunsTab Tab);

internal static class StatCards
{
    public static IReadOnlyList<StatCard> Of(AgentRunsCounts? counts)
    {
        if (counts is null)
        {
            return
            [
                new("needs a person", "-", "runs that wait for an approval", false, AgentRunsTab.Attention),
                new("held", "-", "quarantined, paused, or out of budget", false, AgentRunsTab.Attention),
                new("running · waiting", "-", "waiting runs hold no worker", false, AgentRunsTab.Running),
                new("failed", "-", "runs that ended as failed", false, AgentRunsTab.Failed),
            ];
        }
        var held = AgentRunsCounts.Held.Select(r => (Reason: r, Count: counts.Waits[r])).ToList();
        var heldTotal = new AgentRunCount(held.Sum(h => h.Count.Count), held.Any(h => h.Count.AtLeast));
        var parts = held.Where(h => h.Count.Count > 0).Select(h => $"{AgentRunsCounts.Text(h.Count)} {HeldWord(h.Reason)}").ToList();
        var failed = counts.Tabs[AgentRunsTab.Failed];
        return
        [
            new("needs a person", AgentRunsCounts.Text(counts.Waits[AgentWaitReason.Approval]), "runs that wait for an approval", false, AgentRunsTab.Attention),
            new("held", AgentRunsCounts.Text(heldTotal), parts.Count == 0 ? "no run is held" : string.Join(" · ", parts), false, AgentRunsTab.Attention),
            new(
                "running · waiting",
                $"{AgentRunsCounts.Text(counts.Tabs[AgentRunsTab.Running])} · {AgentRunsCounts.Text(counts.Tabs[AgentRunsTab.Waiting])}",
                "waiting runs hold no worker",
                false,
                AgentRunsTab.Running),
            new("failed", AgentRunsCounts.Text(failed), "runs that ended as failed", failed.Count > 0, AgentRunsTab.Failed),
        ];
    }

    private static string HeldWord(AgentWaitReason reason) => reason switch
    {
        AgentWaitReason.Quarantined => "quarantined",
        AgentWaitReason.Paused => "paused",
        _ => "budget exhausted",
    };
}

/// <summary>Why a row needs a person, or why it is close to.</summary>
internal sealed record RunWhy(string Tone, string Text, string? Sub);

/// <summary>A row's run-budget meter.</summary>
internal abstract record RunSpend
{
    private RunSpend()
    {
    }

    public static RunSpend None { get; } = new Absent();

    /// <summary>The run has no own budget with a limit, or this page could not read it.</summary>
    public sealed record Absent : RunSpend;

    /// <summary>The Agents gate denies the caller this run's budgets.</summary>
    public sealed record Denied(string Why) : RunSpend;

    public sealed record Shown(Meter Meter) : RunSpend;
}

/// <summary>
/// The chain glyph: up to <see cref="AgentRunsRows.GlyphCells"/> cells, one per node execution, the last one toned by
/// where the run is now. The summary has no slots, so the glyph draws only the count and the state.
/// </summary>
internal sealed record RunGlyph(bool More, int Cells, string Tone, string Label);

internal sealed record RunRow(AgentRunSummary Run, RunWhy? Why, RunGlyph Glyph, RunSpend Spend, string Age, bool Ended);

internal static class AgentRunsRows
{
    public const int GlyphCells = 12;

    public const double NearBudgetPercent = 90;

    public static RunRow Row(AgentRunSummary run, RunSpend spend, DateTimeOffset now)
    {
        var ended = run.EndedAt is not null;
        var near = !ended && spend is RunSpend.Shown { Meter: var meter } && (meter.Over || meter.Percent >= NearBudgetPercent) ? meter : null;
        return new RunRow(run, Why(run, near, now), Glyph(run), spend, Age(run, now), ended);
    }

    public static RunWhy? Why(AgentRunSummary run, Meter? nearBudget, DateTimeOffset now)
    {
        var tone = State(run).Tone;
        if (run.Status == AgentRunStatus.Failed)
        {
            return new(tone, "Failed", run.FailureReason);
        }
        if (run is { Status: AgentRunStatus.Waiting, Wait: { } wait })
        {
            var since = wait.Since is { } at ? $"for {Elapsed(now - at)}" : null;
            var text = wait.Reason switch
            {
                AgentWaitReason.Approval => "Needs approval",
                AgentWaitReason.Quarantined => "Quarantined",
                AgentWaitReason.Paused => "Paused",
                AgentWaitReason.BudgetExhausted => "Budget exhausted",
                _ => null,
            };
            if (text is not null)
            {
                return new(tone, text, since);
            }
        }
        return nearBudget is { Limit: { } limit } meter
            ? new("amber", "Near budget", $"{meter.Unit} {Number(meter.Consumed)} / {Number(limit)}")
            : null;
    }

    /// <summary>
    /// The tone and word of where a run is now. The reason label and the chain glyph's last cell both read it, so they
    /// never disagree: red for a run that failed or that a quarantine or an exhausted budget holds, amber for every
    /// other wait, blue running, green completed, grey cancelled or drained.
    /// </summary>
    public static (string Tone, string Word) State(AgentRunSummary run) => (run.Status, run.Wait?.Reason) switch
    {
        (AgentRunStatus.Running, _) => ("wave", "running"),
        (AgentRunStatus.Waiting, AgentWaitReason.Quarantined) => ("red", "quarantined"),
        (AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted) => ("red", "budget exhausted"),
        (AgentRunStatus.Waiting, AgentWaitReason.Paused) => ("amber", "paused"),
        (AgentRunStatus.Waiting, AgentWaitReason.Approval) => ("amber", "needs approval"),
        (AgentRunStatus.Waiting, _) => ("amber", "waiting"),
        (AgentRunStatus.Failed, _) => ("red", "failed"),
        (AgentRunStatus.Completed, _) => ("green", "completed"),
        (AgentRunStatus.Cancelled, _) => ("grey", "cancelled"),
        _ => ("grey", "drained"),
    };

    public static RunGlyph Glyph(AgentRunSummary run)
    {
        var (tone, state) = State(run);
        var count = run.NodeExecutions;
        return new RunGlyph(count > GlyphCells, Math.Min(count, GlyphCells), tone, $"{Number(count)} node {(count == 1 ? "execution" : "executions")}, {state}");
    }

    public static string Age(AgentRunSummary run, DateTimeOffset now)
        => run.EndedAt is { } ended ? $"took {Duration(ended - run.StartedAt)}" : Elapsed(now - run.StartedAt);

    /// <summary>
    /// The meter of a run's own budget: of the run's own budgets that have a limit, the one it has used most of.
    /// <paramref name="budgets"/> are the run's own budget rows, by unit.
    /// </summary>
    public static RunSpend Spend(Guid runId, IEnumerable<AgentBudgetView> budgets)
    {
        var meters = budgets.Where(b => b.Limit is not null).Select(b => BudgetMeter(b, runId)).ToList();
        return meters.Count == 0
            ? RunSpend.None
            : new RunSpend.Shown(meters.OrderByDescending(m => m.Over).ThenByDescending(m => m.Percent ?? 0).First());
    }

    /// <summary>
    /// The filter that finds the runs a quarantine or a disable holds: the waiting runs whose wait it names, inside its
    /// scope. Null for another verb, and for a scope that no filter can name, such as one run or one execution.
    /// </summary>
    public static AgentRunFilter? HeldBy(AgentControl control)
    {
        AgentWaitReason? reason = control.Verb switch
        {
            ControlVerb.Quarantine => AgentWaitReason.Quarantined,
            ControlVerb.Disable => AgentWaitReason.Paused,
            _ => null,
        };
        if (reason is null)
        {
            return null;
        }
        var held = new AgentRunFilter { Status = AgentRunStatus.Waiting, WaitReason = reason };
        return control.Scope switch
        {
            { Kind: ControlScopeKind.Attribute } scope => held with { Attributes = ScopeAttributes.Empty.With(scope.Key, scope.Value) },
            var scope when scope == AgentControlScope.Global => held,
            _ => null,
        };
    }

    public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

internal sealed record ControlLine(AgentControl Control, string? Held, ActionButton? Button);

internal sealed record ControlsCard(string Gate, bool Unset, bool Shown, IReadOnlyList<ControlLine> Lines, int Hidden);

internal abstract record AgentRunsPageModel(string BasePath)
{
    public sealed record Denied(string BasePath, string Gate, bool Unset) : AgentRunsPageModel(BasePath);

    public sealed record Shown : AgentRunsPageModel, IActionForms
    {
        public Shown(string basePath)
            : base(basePath)
        {
        }

        public required DateTimeOffset Now { get; init; }

        public required AgentRunsQuery Query { get; init; }

        public required RunsScope Scope { get; init; }

        public AgentRunNotice? Notice { get; init; }

        public AgentRunsCounts? Counts { get; init; }

        public required IReadOnlyList<RunRow> Rows { get; init; }

        public AgentRunCursor? Next { get; init; }

        public required IReadOnlyList<string> Agents { get; init; }

        public required ControlsCard Controls { get; init; }

        public string AntiforgeryField { get; init; } = "";

        public string AntiforgeryToken { get; init; } = "";

        public string? FormsLocked { get; init; }

        public string? LockOf(ActionButton button) => button.Locked ?? FormsLocked;

        public IEnumerable<KeyValuePair<string, string>> BackFields => Query.Fields();

        public string Href(AgentRunsQuery query) => query.Href(BasePath);
    }
}
