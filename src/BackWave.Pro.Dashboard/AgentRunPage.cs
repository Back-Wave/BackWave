using System.Globalization;
using System.Text;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

internal enum AgentRunTab
{
    Execution,

    Timeline,

    State,

    Audit,

    Controls,

    Children,
}

internal enum InspectorTab
{
    Diff,

    In,

    Out,

    Attempts,
}

internal sealed record AgentRunQuery(
    AgentRunTab Tab, Guid? Sel, GraphKey? Node, InspectorTab? ITab, bool System, Guid? Segment, bool AllSteps)
{
    public static AgentRunQuery Default { get; } = new(AgentRunTab.Execution, null, null, null, false, null, false);

    public long After { get; init; }

    public bool Compress { get; init; } = true;

    public AgentRunCursor? ChildrenAfter { get; init; }

    public static AgentRunQuery Parse(Func<string, string?> get) => new AgentRunQuery(
        get("tab") switch
        {
            "timeline" => AgentRunTab.Timeline,
            "state" => AgentRunTab.State,
            "audit" => AgentRunTab.Audit,
            "controls" => AgentRunTab.Controls,
            "children" => AgentRunTab.Children,
            _ => AgentRunTab.Execution,
        },
        Guid.TryParse(get("sel"), out var sel) ? sel : null,
        GraphKey.Parse(get("node")),
        get("itab") switch
        {
            "diff" => InspectorTab.Diff,
            "in" => InspectorTab.In,
            "out" => InspectorTab.Out,
            "attempts" => InspectorTab.Attempts,
            _ => null,
        },
        get("system") == "1",
        Guid.TryParse(get("segment"), out var segment) ? segment : null,
        get("steps") == "all")
    {
        After = long.TryParse(get("after"), NumberStyles.None, CultureInfo.InvariantCulture, out var after) ? after : 0,
        Compress = get("compress") != "0",
        ChildrenAfter = ParseCursor(get("after")),
    }.Trim();

    // A Child runs page cursor: the last child's start in UTC ticks, then its run id.
    private static AgentRunCursor? ParseCursor(string? value)
        => value?.Split('_') is [var ticks, var id]
            && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.MaxValue.UtcTicks
            && Guid.TryParse(id, out var runId)
            ? new AgentRunCursor(new DateTimeOffset(at, TimeSpan.Zero), runId)
            : null;

    private AgentRunQuery Trim() => Tab switch
    {
        AgentRunTab.Execution => Default with { Sel = Sel, Node = Node, ITab = ITab, System = System, Segment = Segment, AllSteps = AllSteps },
        AgentRunTab.Timeline => Default with { Tab = Tab, Sel = Sel, ITab = ITab, System = System, AllSteps = AllSteps, Compress = Compress },
        AgentRunTab.Audit => Default with { Tab = Tab, Sel = Sel, After = After },
        AgentRunTab.Children => Default with { Tab = Tab, Sel = Sel, ChildrenAfter = ChildrenAfter },
        _ => Default with { Tab = Tab, Sel = Sel },
    };

    public IEnumerable<KeyValuePair<string, string>> Pairs()
    {
        var kept = Trim();
        if (kept.Tab != AgentRunTab.Execution)
        {
            yield return new("tab", kept.Tab.ToString().ToLowerInvariant());
        }
        if (kept.Sel is { } sel)
        {
            yield return new("sel", sel.ToString("D"));
        }
        if (kept.Node is { } node)
        {
            yield return new("node", node.Id);
        }
        if (kept.ITab is { } itab)
        {
            yield return new("itab", itab.ToString().ToLowerInvariant());
        }
        if (kept.System)
        {
            yield return new("system", "1");
        }
        if (kept.Segment is { } segment)
        {
            yield return new("segment", segment.ToString("D"));
        }
        if (kept.AllSteps)
        {
            yield return new("steps", "all");
        }
        if (kept.After > 0)
        {
            yield return new("after", kept.After.ToString(CultureInfo.InvariantCulture));
        }
        if (!kept.Compress)
        {
            yield return new("compress", "0");
        }
        if (kept.ChildrenAfter is { } older)
        {
            yield return new("after", FormattableString.Invariant($"{older.StartedAt.UtcTicks}_{older.RunId:N}"));
        }
    }

    public string Href(string basePath, Guid runId, string? notice = null)
    {
        IEnumerable<KeyValuePair<string, string>> pairs = notice is null ? Pairs() : [new("notice", notice), .. Pairs()];
        var query = string.Join("&", pairs.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        return RunPath(basePath, runId) + (query.Length == 0 ? "" : "?" + query);
    }

    public static string RunPath(string basePath, Guid runId) => $"{basePath}/agents/runs/{runId:D}";
}

internal enum AgentRunNotice
{
    Applied,

    Lifted,

    Released,

    AlreadyLifted,

    ControlGone,

    ControlNotMatching,

    ControlOutsideView,

    RerunRequested,

    RerunRefused,

    NotThisRun,

    ScopeNotOffered,

    ReasonRequired,

    FormStale,

    Approved,

    Rejected,

    ApprovalGone,

    ApproveDenied,

    ApproverIneligible,

    ApprovalNotPosted,

    BudgetSet,

    BudgetNotOffered,

    BudgetNotSet,

    GateDenied,

    Refused,
}

internal static class AgentRunNotices
{
    private static readonly Dictionary<AgentRunNotice, (string Code, bool Changed, string Text)> Table = new()
    {
        [AgentRunNotice.Applied] = ("applied", true, "The control is applied."),
        [AgentRunNotice.Lifted] = ("lifted", true, "The control is lifted."),
        [AgentRunNotice.Released] = ("released", true, "The quarantine is released."),
        [AgentRunNotice.AlreadyLifted] = ("already-lifted", false, "The control was lifted already. Nothing changed."),
        [AgentRunNotice.ControlGone] = ("control-gone", false, "The control is no longer active: it was lifted, released, or removed. Nothing changed."),
        [AgentRunNotice.ControlNotMatching] = ("control-not-matching", false, "That control does not match this run. Nothing changed."),
        [AgentRunNotice.ControlOutsideView] = ("control-outside-view", false, "That control also reaches runs outside your view, so this page does not end it. Nothing changed."),
        [AgentRunNotice.RerunRequested] = ("rerun", true, "The rerun is requested. It runs the node again from the same checkpoint."),
        [AgentRunNotice.RerunRefused] = ("rerun-refused", false, "The rerun was refused: the execution is not one a rerun can run again now. Nothing changed."),
        [AgentRunNotice.NotThisRun] = ("not-this-run", false, "That execution is not a step of this run. Nothing changed."),
        [AgentRunNotice.ScopeNotOffered] = ("scope", false, "That scope is not one this page offers for this run. Nothing changed."),
        [AgentRunNotice.ReasonRequired] = ("reason", false, "A reason is required. Nothing changed."),
        [AgentRunNotice.FormStale] = ("form", false, "The form is out of date. Reload the page and try again. Nothing changed."),
        [AgentRunNotice.Approved] = ("approved", true, "The approval is posted."),
        [AgentRunNotice.Rejected] = ("rejected", true, "The rejection is posted."),
        [AgentRunNotice.ApprovalGone] = ("approval-gone", false, "No approval of that action waits on this run now. Nothing changed."),
        [AgentRunNotice.ApproveDenied] = ("approve-denied", false, "The dashboard does not let you answer this approval. Nothing changed."),
        [AgentRunNotice.ApproverIneligible] = ("approver-ineligible", false, "The app's approver check does not accept you for this action. Nothing changed."),
        [AgentRunNotice.ApprovalNotPosted] = ("approval-not-posted", false, "The answer was not posted: the run no longer takes it. Nothing changed."),
        [AgentRunNotice.BudgetSet] = ("budget", true, "The budget's limit is set."),
        [AgentRunNotice.BudgetNotOffered] = ("budget-not-offered", false, "That budget is not one this run draws on, or the limit is not a whole number of at least 0. Nothing changed."),
        [AgentRunNotice.BudgetNotSet] = ("budget-not-set", false, "The budget was not set: it no longer exists or is not declared. Nothing changed."),
        [AgentRunNotice.GateDenied] = ("denied", false, "An Agents gate denied this action. Nothing changed."),
        [AgentRunNotice.Refused] = ("refused", false, "The operator refused this action. Nothing changed."),
    };

    public static string Code(AgentRunNotice notice) => Table[notice].Code;

    public static string Text(AgentRunNotice notice) => Table[notice].Text;

    public static string Text(AgentRunNotice notice, AgentRun run)
        => Outcome(notice, run) is { } outcome ? $"{Table[notice].Text} {outcome}" : Table[notice].Text;

    private static string? Outcome(AgentRunNotice notice, AgentRun run) => (notice, run) switch
    {
        (not (AgentRunNotice.Applied or AgentRunNotice.Lifted or AgentRunNotice.Released or AgentRunNotice.Approved
            or AgentRunNotice.Rejected or AgentRunNotice.BudgetSet), _) => null,
        (_, { Status: AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained })
            => $"This run ended as {run.Status}.",
        (AgentRunNotice.Approved or AgentRunNotice.Rejected, { Status: AgentRunStatus.Waiting, Wait.Reason: AgentWaitReason.Approval })
            => "This run takes it at its next step.",
        (AgentRunNotice.Approved or AgentRunNotice.Rejected, { Status: AgentRunStatus.Waiting, Wait.Approval: not null })
            => "This run takes it when the hold ends.",
        (AgentRunNotice.Approved or AgentRunNotice.Rejected, _) => "This run took it and goes on.",
        (_, { Status: AgentRunStatus.Waiting, Wait.Reason: AgentWaitReason.Quarantined or AgentWaitReason.Paused })
            => notice == AgentRunNotice.Applied ? "This run is held now." : "Another control still holds this run.",
        (AgentRunNotice.BudgetSet, { Status: AgentRunStatus.Waiting, Wait.Reason: AgentWaitReason.BudgetExhausted })
            => "This run still waits: a budget is still too low for its next effect.",
        (AgentRunNotice.Applied, _) => "This run sees it at its next node start.",
        (_, { Status: AgentRunStatus.Waiting }) => "This run is back at its wait.",
        _ => "This run goes on.",
    };

    public static bool Changed(AgentRunNotice notice) => Table[notice].Changed;

    public static AgentRunNotice? Parse(string? code)
    {
        foreach (var (notice, entry) in Table)
        {
            if (entry.Code == code)
            {
                return notice;
            }
        }
        return null;
    }
}

internal sealed record ScopeOffer(string Token, string Label, string Code, AgentControlScope Scope);

internal sealed record AgentViewReach(ScopeAttributes Filter)
{
    public static AgentViewReach Of(AgentViewAccess access) => new(access.Filter);

    public bool Unfiltered => Filter.Count == 0;

    public bool Covers(AgentControlScope scope) => Unfiltered || scope is { Kind: ControlScopeKind.Attribute } && IsFilter(scope.Key, scope.Value);

    // A scope attribute reaches only runs inside the filter when the filter is that one pair: a filter of two pairs
    // hides runs that have one of them.
    public bool IsFilter(string key, string value) => Filter.Count == 1 && Filter.TryGetValue(key, out var only) && only == value;
}

internal sealed record AgentRunReach(AgentViewReach View, Guid RunId, IReadOnlySet<Guid> Executions)
{
    public static AgentRunReach Of(AgentViewAccess access, Guid runId, IEnumerable<AgentSlotView> slots)
        => new(AgentViewReach.Of(access), runId, slots.Select(s => s.ExecutionId).ToHashSet());

    public bool Covers(AgentControlScope scope) => View.Unfiltered || scope switch
    {
        { Kind: ControlScopeKind.Level, Key: ControlLevels.Execution } => Guid.TryParse(scope.Value, out var id) && Executions.Contains(id),
        { Kind: ControlScopeKind.Level, Key: ControlLevels.Run } => scope.Value == RunId.ToString("D"),
        _ => View.Covers(scope),
    };

    public bool Covers(AgentBudgetScope scope) => View.Unfiltered
        || (scope.Key == ReservedKeys.Run ? scope.Value == RunId.ToString("D") : scope.Value is { } value && View.IsFilter(scope.Key, value));
}

internal static class ScopeOffers
{
    public static IReadOnlyList<ScopeOffer> For(AgentRun run, Guid? execution, AgentRunReach reach)
    {
        var offers = new List<ScopeOffer>();
        if (execution is { } id)
        {
            offers.Add(Of($"execution:{id:D}", AgentControlScope.Execution(id)));
        }
        offers.Add(Of("run", AgentControlScope.Run(run.RunId)));
        foreach (var (key, value) in run.Attributes)
        {
            offers.Add(Of($"attribute:{key}", AgentControlScope.Attribute(key, value)));
        }
        offers.Add(Of("agent", AgentControlScope.Definition(run.Agent)));
        return [.. offers.Where(offer => reach.Covers(offer.Scope))];
    }

    public static string Code(AgentControlScope scope, bool shortIds) => scope switch
    {
        { Kind: ControlScopeKind.Attribute } => $"AgentControlScope.Attribute(\"{scope.Key}\", \"{scope.Value}\")",
        { Key: ControlLevels.Execution or ControlLevels.Run } when Guid.TryParse(scope.Value, out var id)
            => $"AgentControlScope.{(scope.Key == ControlLevels.Run ? "Run" : "Execution")}({(shortIds ? Short(id) + "…" : id.ToString("D"))})",
        _ => $"AgentControlScope.Definition(\"{scope.Value}\")",
    };

    private static ScopeOffer Of(string token, AgentControlScope scope) => new(token, Code(scope, shortIds: false), Code(scope, shortIds: true), scope);

    public static AgentControlScope? Find(string? token, AgentRun run, IReadOnlyList<AgentSlotView> slots, AgentRunReach reach)
    {
        const string execution = "execution:";
        Guid? id = token is not null && token.StartsWith(execution, StringComparison.Ordinal)
            && Guid.TryParse(token.AsSpan(execution.Length), out var parsed) && slots.Any(s => s.ExecutionId == parsed)
            ? parsed
            : null;
        return For(run, id, reach).FirstOrDefault(offer => offer.Token == token)?.Scope;
    }
}

internal sealed record BudgetOffer(string Token, string Label, AgentBudgetView Budget)
{
    public static IReadOnlyList<BudgetOffer> For(IReadOnlyList<AgentBudgetView> budgets, AgentRunReach reach)
        => [.. budgets.Where(b => b is { Limit: not null, Scope.Value: not null } && reach.Covers(b.Scope))
            .Select(b => new BudgetOffer(
                $"{b.Scope.Key}={b.Scope.Value}/{b.Unit}",
                $"{BudgetLabel(b.Scope, reach.RunId)} · {b.Unit} · {b.Consumed.ToString("N0", CultureInfo.InvariantCulture)} / {b.Limit!.Value.ToString("N0", CultureInfo.InvariantCulture)}",
                b))];
}

internal static class ActionLocks
{
    public static string? Of(string action, bool dashboardAllows, string gate, bool gateSet, bool gateAllows)
    {
        var reasons = new List<string>(2);
        if (!dashboardAllows)
        {
            reasons.Add($"The dashboard's AuthorizeAgentAction denies you the {action} action.");
        }
        if (!gateSet)
        {
            reasons.Add($"{gate} is not set on this host, so it denies every request.");
        }
        else if (!gateAllows)
        {
            reasons.Add($"{gate} denied this request.");
        }
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
    }

    public static string? OfApproval(bool dashboardAllows)
        => dashboardAllows ? null : "The dashboard's AuthorizeApprove does not allow you to answer this approval.";
}

internal static class AgentRunVisibility
{
    public static bool Allows(AgentViewAccess access, IEnumerable<KeyValuePair<string, string>> attributes)
    {
        var have = attributes.ToLookup(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return access.Filter.All(want => have[want.Key].Contains(want.Value, StringComparer.Ordinal));
    }
}

internal sealed record ActionDialog(string Title, string Url, string Submit, string Blurb)
{
    public IReadOnlyList<ScopeOffer> Scopes { get; init; } = [];

    public IReadOnlyList<BudgetOffer> Budgets { get; init; } = [];

    public bool AsksReason { get; init; }

    public bool ReasonRequired { get; init; }

    public IReadOnlyList<KeyValuePair<string, string>> Hidden { get; init; } = [];

    public string Tone { get; init; } = "primary";

    public DialogAnswer? Answer { get; init; }

    public RequestPreview? Preview { get; init; }
}

internal sealed record RequestPreview(ControlVerb Verb, string Actor);

internal sealed record DialogAnswer(string Verb, string ActionHash, string Actor);

internal sealed record ActionButton(string Id, string Label, string Tone, string? Locked, ActionDialog Dialog);

internal interface IActionForms
{
    string AntiforgeryField { get; }

    string AntiforgeryToken { get; }

    IEnumerable<KeyValuePair<string, string>> BackFields { get; }

    string? LockOf(ActionButton button);
}

internal sealed record HoldCallout(
    AgentWaitReason Reason, AgentControlMatch? Match, AgentControl? Control, AgentControlDecision? Decision, string ExplainGate, ActionButton? Button);

internal sealed record ApprovalCallout(AgentPendingApproval Approval, DateTimeOffset? Since, DateTimeOffset? Expires, ActionButton Approve, ActionButton Reject);

internal sealed record FailedCallout(AgentSlotView? Slot, ActionButton? Rerun)
{
    public static AgentSlotView? SlotOf(IEnumerable<AgentSlotView> slots) => slots.LastOrDefault(FailsRun);

    private static bool FailsRun(AgentSlotView slot) => slot.Branch is null
        && (slot.Status == AgentSlotStatus.Failed || slot.Decision is AgentSlotDecision.Fail or AgentSlotDecision.Refuse or AgentSlotDecision.End { Status: AgentRunStatus.Failed });
}

internal sealed record BudgetCallout(string Title, ActionButton? Raise, string? NoRaise);

internal sealed record RunCallouts(
    HoldCallout? Hold, ApprovalCallout? Approval, Guid? Child, FailedCallout? Failed, BudgetCallout? Budget, DateTimeOffset? DelayUntil);

internal sealed record StatesView(JsonElement? Input, JsonElement? Output, string? Hidden);

internal sealed record EffectView(
    string Effect, string Decision, string Tone, string? ActionHash, IReadOnlyList<string> Required,
    JsonElement? Parameters, string? ParametersHidden, ActionButton? Approve, ActionButton? Reject);

internal sealed record InspectorView
{
    public required AgentSlotView Slot { get; init; }

    public required IReadOnlyList<AgentSlotView> Visits { get; init; }

    public required InspectorTab Tab { get; init; }

    public required int SegmentNumber { get; init; }

    public AgentControlMatch? Hold { get; init; }

    public IReadOnlyList<BranchOutcome> JoinOutcomes { get; init; } = [];

    public EffectView? Effect { get; init; }

    public StatesView? States { get; init; }

    public IReadOnlyList<AttemptRow>? Attempts { get; init; }

    public bool HistoryOff { get; init; }

    public bool FailureDetailHidden { get; init; }

    public IReadOnlyList<ActionButton> Buttons { get; init; } = [];

    public string? HintScope { get; init; }

    public string Hint { get; init; } = "";
}

internal sealed record ExecutionView
{
    public required AgentGraphLayout Graph { get; init; }

    public required AgentGraphModel Model { get; init; }

    public GraphKey? SelectedKey { get; init; }

    public required IReadOnlyList<StepEntry> Steps { get; init; }

    public SlotWait? Waiting { get; init; }

    public required Guid Segment { get; init; }

    public required IReadOnlyList<Guid> Segments { get; init; }

    public InspectorView? Inspector { get; init; }
}

internal sealed record ControlRow(AgentControlMatch Match, AgentControl? Control, string? Held, ActionButton? Button);

internal sealed record GatePill(string Label, bool Allows, string? Note, bool Asked = true);

// The Child runs tab: the run's direct children, newest first, from the run summaries. The count labels the tab on
// every tab; a page of rows is read only while the tab is open.
internal abstract record ChildRunsView
{
    public sealed record Denied(string Gate, bool Unset) : ChildRunsView;

    public sealed record Listed(AgentRunCount Count, AgentRunPage? Page) : ChildRunsView;
}

internal sealed record ControlsView(string ExplainGate, AgentControlDecision? Decision, IReadOnlyList<ControlRow> Rows, IReadOnlyList<GatePill> Gates);

internal abstract record AgentRunPageModel(string BasePath, Guid RunId)
{
    public sealed record Denied(string BasePath, Guid RunId, string Gate, bool Unset) : AgentRunPageModel(BasePath, RunId);

    public sealed record Unregistered(string BasePath, Guid RunId, string Agent) : AgentRunPageModel(BasePath, RunId);

    public sealed record Shown : AgentRunPageModel, IActionForms
    {
        public Shown(string basePath, Guid runId)
            : base(basePath, runId)
        {
        }

        public required DateTimeOffset Now { get; init; }

        public required AgentRun Run { get; init; }

        public required AgentRunQuery Query { get; init; }

        public AgentRunNotice? Notice { get; init; }

        public GraphKey? Current { get; init; }

        public AgentControlMatch? HoldMatch { get; init; }

        public required IReadOnlyList<Meter> Meters { get; init; }

        public string? BudgetsHidden { get; init; }

        public required RunCallouts Callouts { get; init; }

        public required IReadOnlyList<ActionButton> HeaderButtons { get; init; }

        public ExecutionView? Execution { get; init; }

        public TimelineView? Timeline { get; init; }

        public JsonElement? State { get; init; }

        public string? StateHidden { get; init; }

        public ControlsView? Controls { get; init; }

        public bool AuditShown { get; init; }

        public AuditView? Audit { get; init; }

        public required ChildRunsView Children { get; init; }

        public string AntiforgeryField { get; init; } = "";

        public string AntiforgeryToken { get; init; } = "";

        public string? FormsLocked { get; init; }

        public string? LockOf(ActionButton button) => button.Locked ?? FormsLocked;

        public IEnumerable<KeyValuePair<string, string>> BackFields => Query.Pairs();

        public string Href(AgentRunQuery query) => query.Href(BasePath, RunId);
    }
}

internal static class AgentRunWords
{
    public static string Scope(AgentControlScope scope) => scope.Kind == ControlScopeKind.Attribute
        ? $"{scope.Key}={scope.Value}"
        : Guid.TryParse(scope.Value, out var id) ? $"{scope.Key} {Short(id)}…" : $"{scope.Key} {scope.Value}";

    public static string Plain(IEnumerable<TextRun> runs)
    {
        var text = new StringBuilder();
        foreach (var run in runs)
        {
            text.Append(run.Text);
        }
        return text.ToString();
    }
}
