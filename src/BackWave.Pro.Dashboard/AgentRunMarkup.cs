using System.Globalization;
using System.Net;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.AspNetCore.Components;

namespace BackWave.Pro.Dashboard;

internal sealed record SlotLook(string Tone, string Label, MarkupString Icon);

internal static class AgentRunMarkup
{
    private static MarkupString Svg(int size, double stroke, string body, string extra = "") => new(
        $"""<svg width="{size}" height="{size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="{stroke.ToString(CultureInfo.InvariantCulture)}" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"{extra}>{body}</svg>""");

    public static readonly MarkupString Check = Svg(14, 2, """<path d="M5 13l4 4L19 7"/>""");

    public static readonly MarkupString Cross = Svg(14, 2, """<path d="M6 6l12 12M18 6L6 18"/>""");

    public static readonly MarkupString Clock = Svg(14, 1.8, """<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>""");

    public static readonly MarkupString Lock = Svg(12, 2, """<rect x="5" y="11" width="14" height="10" rx="2"/><path d="M8 11V7a4 4 0 0 1 8 0v4"/>""");

    public static readonly MarkupString Snow = Svg(14, 1.8, """<path d="M12 2v20M4.9 6.5l14.2 11M19.1 6.5L4.9 17.5"/>""");

    public static readonly MarkupString Pause = Svg(14, 2, """<path d="M9 6v12M15 6v12"/>""");

    public static readonly MarkupString Hand = Svg(14, 1.8, """<path d="M8 13V5.5a1.5 1.5 0 0 1 3 0V12M11 11V4a1.5 1.5 0 0 1 3 0v7M14 11V5.5a1.5 1.5 0 0 1 3 0V14c0 4-2.5 7-6 7s-5-2-6.5-4.5L3 13.5a1.5 1.5 0 0 1 2.5-1.6L8 15"/>""");

    public static readonly MarkupString Branch = Svg(14, 1.8, """<circle cx="6" cy="5" r="2"/><circle cx="6" cy="19" r="2"/><circle cx="18" cy="8" r="2"/><path d="M6 7v10M18 10c0 4-6 3-11 7"/>""");

    public static readonly MarkupString Child = Svg(14, 1.8, """<path d="M5 4v10a3 3 0 0 0 3 3h11M15 13l4 4-4 4"/>""");

    public static readonly MarkupString Gate = Svg(14, 1.8, """<path d="M12 3l9 9-9 9-9-9z"/>""");

    public static readonly MarkupString Next = Svg(12, 2, """<path d="M9 6l6 6-6 6"/>""");

    public static readonly MarkupString Previous = Svg(12, 2, """<path d="M15 6l-6 6 6 6"/>""");

    public static readonly MarkupString Spin = new("""<span class="ag-spin" aria-hidden="true"></span>""");

    public static readonly MarkupString Ink = new("""<span class="bw-tab__ink"></span>""");

    public static MarkupString Code(string json) => BackWave.Dashboard.PayloadHighlighter.Highlight(json) ?? new(WebUtility.HtmlEncode(json));

    public static string Tone(AgentRunStatus status) => status switch
    {
        AgentRunStatus.Running => "wave",
        AgentRunStatus.Waiting => "amber",
        AgentRunStatus.Completed => "green",
        AgentRunStatus.Failed => "red",
        _ => "navy",
    };

    public static string Tone(AgentWaitReason reason)
        => reason is AgentWaitReason.Quarantined or AgentWaitReason.BudgetExhausted ? "red" : "amber";

    public static string Words(AgentWaitReason reason) => reason switch
    {
        AgentWaitReason.Paused => "Paused by a disable",
        AgentWaitReason.BudgetExhausted => "Budget exhausted",
        AgentWaitReason.Child => "Child run",
        _ => reason.ToString(),
    };

    public static SlotLook Look(AgentSlotView slot) => slot.Status switch
    {
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.Fail => new("red", "Failed the run", Cross),
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.Refuse => new("red", "Refused: node missing", Cross),
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Denied } => new("red", "Denied", Cross),
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.End { Status: AgentRunStatus.Failed } => new("red", "Ended the run", Cross),
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.End { NodeRan: true } => new("navy", "Result not kept", Cross),
        AgentSlotStatus.Committed when slot.Decision is AgentSlotDecision.End end => new("navy", $"Ended the run {end.Status}", Cross),
        AgentSlotStatus.Committed => new("green", "Succeeded", Check),
        AgentSlotStatus.Failed => new("red", "Failed", Cross),
        AgentSlotStatus.Cancelled => new("navy", "Cancelled", Cross),
        AgentSlotStatus.Running => new("wave", "Running", Spin),
        AgentSlotStatus.Retrying => new("amber", "Retrying", Clock),
        _ => new("amber", "Waiting", Clock),
    };

    public static string Tone(GraphNodeState state) => state switch
    {
        GraphNodeState.Succeeded => "green",
        GraphNodeState.Failed => "red",
        GraphNodeState.Running => "wave",
        GraphNodeState.Waiting or GraphNodeState.Held => "amber",
        GraphNodeState.Cancelled => "navy",
        _ => "off",
    };

    public static MarkupString Icon(GraphNodeState state) => state switch
    {
        GraphNodeState.Succeeded => Check,
        GraphNodeState.Failed or GraphNodeState.Cancelled => Cross,
        GraphNodeState.Running => Spin,
        GraphNodeState.Waiting or GraphNodeState.Held => Clock,
        _ => default,
    };

    public static string StateWord(GraphNodeState state) => state switch
    {
        GraphNodeState.Succeeded => "succeeded",
        GraphNodeState.Failed => "failed",
        GraphNodeState.Running => "running",
        GraphNodeState.Waiting => "waiting",
        GraphNodeState.Held => "held",
        GraphNodeState.Cancelled => "stopped",
        _ => "not visited",
    };

    public static string GateClass(GraphNodeState state) => state switch
    {
        GraphNodeState.Succeeded => "ok",
        GraphNodeState.Waiting or GraphNodeState.Held => "waiting",
        GraphNodeState.Failed => "failed",
        GraphNodeState.Running => "running",
        GraphNodeState.Cancelled => "cancelled",
        _ => "unvisited",
    };

    public static string EdgeClass(PlacedEdge edge) => edge.Edge.Kind switch
    {
        GraphEdgeKind.FanOut when edge.Back || edge.Edge.From == edge.Edge.To => "ag-edge--loop",
        GraphEdgeKind.FanOut => "ag-edge--fanout",
        GraphEdgeKind.Start => "ag-edge--start",
        GraphEdgeKind.End => "ag-edge--end",
        GraphEdgeKind.Join => "ag-edge--join",
        GraphEdgeKind.Signal => "ag-edge--signal",
        GraphEdgeKind.Pending => "ag-edge--pending",
        GraphEdgeKind.Child => "ag-edge--child",
        GraphEdgeKind.Delay => "ag-edge--delay",
        _ => "",
    };

    public static string Tone(ControlVerb verb) => verb switch
    {
        ControlVerb.Quarantine or ControlVerb.Revoke => "red",
        ControlVerb.Disable => "amber",
        _ => "navy",
    };

    public static string Tone(AttemptOutcome outcome) => outcome switch
    {
        AttemptOutcome.Succeeded => "green",
        AttemptOutcome.Running => "wave",
        AttemptOutcome.Cancelled => "navy",
        _ => "red",
    };

    public static string Tone(BranchEnd end) => end switch
    {
        BranchEnd.Completed => "green",
        BranchEnd.Failed => "red",
        BranchEnd.Open => "wave",
        _ => "navy",
    };

    public static string ButtonClass(string tone) => tone.Length == 0 ? "bw-btn bw-btn--sm" : $"bw-btn bw-btn--sm bw-btn--{tone}";
}
