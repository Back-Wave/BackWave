using System.Globalization;
using BackWave.Pro.Agents;
using BackWave.Storage;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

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

internal sealed record AgentRunsTabInfo(AgentRunsTab Tab, string Code, string Label, AgentRunFilter Filter, Func<AgentRunCounts, AgentRunCount> Count);

internal static class AgentRunsTabs
{
    public static IReadOnlyList<AgentRunsTabInfo> All { get; } =
    [
        new(AgentRunsTab.Attention, "attention", "Needs attention", new() { NeedsAttention = true }, c => c.NeedsAttention),
        new(AgentRunsTab.All, "all", "All", new(), c => c.All),
        Status(AgentRunsTab.Running, "running", "Running", AgentRunStatus.Running),
        Status(AgentRunsTab.Waiting, "waiting", "Waiting", AgentRunStatus.Waiting),
        Status(AgentRunsTab.Completed, "completed", "Completed", AgentRunStatus.Completed),
        Status(AgentRunsTab.Failed, "failed", "Failed", AgentRunStatus.Failed),
        Status(AgentRunsTab.Cancelled, "cancelled", "Cancelled", AgentRunStatus.Cancelled),
        Status(AgentRunsTab.Drained, "drained", "Drained", AgentRunStatus.Drained),
    ];

    public static AgentRunsTabInfo Of(AgentRunsTab tab) => All[(int)tab];

    private static AgentRunsTabInfo Status(AgentRunsTab tab, string code, string label, AgentRunStatus status)
        => new(tab, code, label, new() { Status = status }, c => c.ByStatus[status]);

    public static AgentRunsTab Parse(string? code) => All.FirstOrDefault(t => t.Code == code)?.Tab ?? AgentRunsTab.Attention;
}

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

internal abstract record RunsScope
{
    private RunsScope()
    {
    }

    public sealed record Listed(string? Agent, ScopeAttributes Attributes) : RunsScope
    {
        public AgentRunFilter Filter(AgentRunFilter of) => of with { Agent = Agent, Attributes = Attributes };
    }

    public sealed record Outside(string Why) : RunsScope;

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

internal static class AgentRunsCounts
{
    public static IReadOnlyList<AgentWaitReason> Held { get; } = [AgentWaitReason.Quarantined, AgentWaitReason.Paused, AgentWaitReason.BudgetExhausted];

    public static IReadOnlyList<AgentWaitReason> ActedOn { get; } = [AgentWaitReason.Approval, .. Held];

    // Past AgentMonitor.MaxRunsCountedByStatus matching runs every grouped count is a partial lower bound, which can
    // read 0+ for runs that need a person; only then does a count report AtLeast below AgentMonitor.MaxCount.
    public static bool IsCut(AgentRunCounts counts)
        => counts.ByStatus.Values.Concat(counts.ByWaitReason.Values).Append(counts.NeedsAttention)
            .Any(c => c.AtLeast && c.Count < AgentMonitor.MaxCount);

    public static AgentRunCounts WithExact(
        AgentRunCounts counts, AgentRunCount attention, AgentRunCount failed, IReadOnlyDictionary<AgentWaitReason, AgentRunCount> waits)
        => counts with
        {
            NeedsAttention = attention,
            ByStatus = new Dictionary<AgentRunStatus, AgentRunCount>(counts.ByStatus) { [AgentRunStatus.Failed] = failed },
            ByWaitReason = counts.ByWaitReason.ToDictionary(p => p.Key, p => waits.GetValueOrDefault(p.Key, p.Value)),
        };

    public static AgentRunCounts WithExact(AgentRunCounts counts, AgentRunCounts needs)
        => WithExact(
            counts,
            needs.NeedsAttention,
            needs.ByStatus[AgentRunStatus.Failed],
            ActedOn.ToDictionary(reason => reason, reason => needs.ByWaitReason[reason]));

    public static AgentRunCounts Zero { get; } = new(
        default,
        default,
        Enum.GetValues<AgentRunStatus>().ToDictionary(s => s, _ => default(AgentRunCount)),
        Enum.GetValues<AgentWaitReason>().ToDictionary(r => r, _ => default(AgentRunCount)));

    public static string Text(AgentRunCount count) => count.Count.ToString("N0", CultureInfo.InvariantCulture) + (count.AtLeast ? "+" : "");
}

internal sealed record StatCard(string Label, string Value, string Sub, bool Red, AgentRunsTab Tab);

internal static class StatCards
{
    public static IReadOnlyList<StatCard> Of(AgentRunCounts? counts)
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
        var held = AgentRunsCounts.Held.Select(r => (Reason: r, Count: counts.ByWaitReason[r])).ToList();
        var heldTotal = new AgentRunCount(held.Sum(h => h.Count.Count), held.Any(h => h.Count.AtLeast));
        var parts = held.Where(h => h.Count.Count > 0).Select(h => $"{AgentRunsCounts.Text(h.Count)} {HeldWord(h.Reason)}").ToList();
        var failed = counts.ByStatus[AgentRunStatus.Failed];
        return
        [
            new("needs a person", AgentRunsCounts.Text(counts.ByWaitReason[AgentWaitReason.Approval]), "runs that wait for an approval", false, AgentRunsTab.Attention),
            new("held", AgentRunsCounts.Text(heldTotal), parts.Count == 0 ? "no run is held" : string.Join(" · ", parts), false, AgentRunsTab.Attention),
            new(
                "running · waiting",
                $"{AgentRunsCounts.Text(counts.ByStatus[AgentRunStatus.Running])} · {AgentRunsCounts.Text(counts.ByStatus[AgentRunStatus.Waiting])}",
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

internal sealed record RunWhy(string Tone, string Text, string? Sub);

internal abstract record RunSpend
{
    private RunSpend()
    {
    }

    public static RunSpend None { get; } = new Absent();

    public sealed record Absent : RunSpend;

    public sealed record Denied(string Why) : RunSpend;

    /// <summary>A budget holds the run, and the row names no budget, for the reason <paramref name="Why"/>.</summary>
    public sealed record HeldByUnnamedBudget(string Why) : RunSpend;

    public sealed record Shown(Meter Meter) : RunSpend;

    /// <summary>The budget that holds the run, as the run page draws it, and the run page's callout text.</summary>
    public sealed record Held(Meter Meter, string Title) : RunSpend;
}

internal sealed record RunGlyph(bool More, int Cells, string Tone, string Label);

internal sealed record RunRow(AgentRunSummary Run, RunWhy? Why, RunGlyph Glyph, RunSpend Spend, string Started, string? Took, bool Ended);

internal static class AgentRunsRows
{
    public const int GlyphCells = 12;

    public const double NearBudgetPercent = 90;

    public static RunRow Row(AgentRunSummary run, RunSpend spend, DateTimeOffset now)
    {
        var ended = run.EndedAt is not null;
        var near = !ended && spend is RunSpend.Shown { Meter: var meter } && (meter.Over || meter.Percent >= NearBudgetPercent) ? meter : null;
        return new RunRow(run, Why(run, near, now), Glyph(run), spend, Ago(run.StartedAt, now), Took(run), ended);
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

    public static string? Took(AgentRunSummary run) => run.EndedAt is { } ended ? $"took {Duration(ended - run.StartedAt)}" : null;

    public static RunSpend Spend(Guid runId, IEnumerable<AgentBudgetView> budgets)
    {
        var meters = budgets.Where(b => b.Limit is not null).Select(b => BudgetMeter(b, runId)).ToList();
        return meters.Count == 0
            ? RunSpend.None
            : new RunSpend.Shown(meters.OrderByDescending(m => m.Over).ThenByDescending(m => m.Percent ?? 0).First());
    }

    public const string HoldNotReadYet = "A budget holds this run, and this list has not read which one yet. Open the run page for its budgets.";

    /// <summary>
    /// The key of the budget that holds <paramref name="run"/>, when the list read which one and
    /// <paramref name="reach"/> lets the viewer see its amounts, as the run page lets them; else null.
    /// </summary>
    public static string? HoldKey(AgentRunSummary run, AgentViewReach reach)
        => run.BudgetHold is { } hold && Reaches(reach, run, hold) ? BudgetRules.Key(hold.Scope.Key, hold.Scope.Value!, hold.Unit) : null;

    /// <summary>
    /// What the run budget cell of budget-held <paramref name="run"/> shows: the holding budget's meter and the run
    /// page's callout text when the list read the hold and <paramref name="row"/>, the budget that
    /// <see cref="HoldKey"/> names; else a dash and why.
    /// </summary>
    public static RunSpend Held(AgentRunSummary run, AgentViewReach reach, BudgetRow? row)
    {
        if (run.BudgetHold is not { } hold)
        {
            return new RunSpend.HeldByUnnamedBudget(HoldNotReadYet);
        }
        var label = $"{AgentRunText.BudgetLabel(hold.Scope, run.RunId)} ({hold.Unit})";
        if (!Reaches(reach, run, hold))
        {
            return new RunSpend.HeldByUnnamedBudget($"The budget {label} holds this run. It also counts runs outside your view, so its amounts are hidden.");
        }
        if (row is null)
        {
            return new RunSpend.HeldByUnnamedBudget($"The budget {label} holds this run. No spend has created it yet, so it has no meter.");
        }
        var budget = new AgentBudgetView
        {
            Scope = hold.Scope, Unit = row.Unit, Mode = row.Mode, Limit = row.Limit, Consumed = row.Consumed, Reserved = row.Reserved,
        };
        return new RunSpend.Held(AgentRunText.BudgetMeter(budget, run.RunId, hold), AgentRunText.BudgetHoldTitle(hold, budget, run.RunId));
    }

    private static bool Reaches(AgentViewReach reach, AgentRunSummary run, BudgetHold hold) => new AgentRunReach(reach, run.RunId, new HashSet<Guid>()).Covers(hold.Scope);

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

internal sealed record ControlLine(AgentControl Control, string? Held, string? HeldDenied, ActionButton? Button);

internal sealed record ControlsCard(string Gate, bool Unset, bool Shown, IReadOnlyList<ControlLine> Lines, int More, bool Hidden)
{
    public static ControlsCard Denied(string gate, bool unset) => new(gate, unset, Shown: false, [], 0, Hidden: false);
}

internal sealed record ControlsPick(IReadOnlyList<AgentControl> Listed, int More, bool Hidden)
{
    public const int SingleRunsListed = 10;

    public static ControlsPick Of(IReadOnlyList<AgentControl> controls, AgentViewReach reach)
    {
        var inView = controls.Where(c => reach.Covers(c.Scope)).ToList();
        var single = inView.Where(OnSingleRun).ToList();
        var more = Math.Max(0, single.Count - SingleRunsListed);
        return new(
            [.. inView.Where(c => !OnSingleRun(c)).OrderBy(c => !Wide(c)), .. single.Skip(more)],
            more,
            inView.Count < controls.Count);
    }

    private static bool Wide(AgentControl control) => control.Scope.Kind == ControlScopeKind.Attribute || control.Scope == AgentControlScope.Global;

    private static bool OnSingleRun(AgentControl control)
        => control.Scope is { Kind: ControlScopeKind.Level, Key: ControlLevels.Run or ControlLevels.Execution };
}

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

        public AgentRunCounts? Counts { get; init; }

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
