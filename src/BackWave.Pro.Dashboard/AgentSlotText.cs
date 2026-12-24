using BackWave.Pro.Agents;
using BackWave.Storage;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

internal sealed record TextRun(string Text, bool Strong = false);

internal static class AgentSlotText
{
    public static IReadOnlyList<TextRun> Decision(AgentSlotView slot, SlotWait? waiting, DateTimeOffset now) => slot switch
    {
        { Decision: null, Status: AgentSlotStatus.Queued } when waiting?.ExecutionId == slot.ExecutionId => Waits(waiting.Wait, slot, now),
        _ => Committed(slot),
    };

    private static IReadOnlyList<TextRun> Waits(AgentWait wait, AgentSlotView slot, DateTimeOffset now)
    {
        var deadline = Deadline(wait.Until ?? slot.DueAt);
        var left = deadline is { } end ? end > now ? Remaining(end - now) : "" : null;
        return wait switch
        {
            { Approval: not null } => [new(left switch { null => "waits for approval", "" => "waits for approval, expired", _ => $"waits for approval, expires in {left}" })],
            { ChildRunId: { } child } => [new("waits for child run "), new(Short(child), true)],
            { WaitKey: { } signal } =>
                [new("waits for signal "), new(signal, true), new(left switch { null => ", no timeout", "" => ", timed out", _ => $", timeout in {left}" })],
            { Reason: AgentWaitReason.Delay } => [new(left switch { null => "delayed", "" => "delayed, due now", _ => $"delayed, runs in {left}" })],
            { Reason: AgentWaitReason.BudgetExhausted } => [new("waits for a budget: too little is left for the effect")],
            { Reason: AgentWaitReason.Quarantined } => [new("held by a quarantine: runs once it is released")],
            { Reason: AgentWaitReason.Paused } => [new("paused by a disable: runs once it is lifted")],
            _ => Committed(slot),
        };
    }

    private static IReadOnlyList<TextRun> Committed(AgentSlotView slot) => slot.Decision switch
    {
        AgentSlotDecision.Continue c => [new("Continue → "), new(c.Next, true)],
        AgentSlotDecision.Complete when slot.Branch is not null => [new("branch Completed")],
        AgentSlotDecision.Complete => [new("Complete: ended the run")],
        AgentSlotDecision.Fail f when slot.Branch is not null => [new($"branch Failed: {f.Reason}")],
        AgentSlotDecision.Fail f => [new($"Fail: {f.Reason}")],
        AgentSlotDecision.Refuse r when slot.Branch is not null => [new($"branch Refused: {r.Reason}")],
        AgentSlotDecision.Refuse r => [new($"Refused: {r.Reason}")],
        AgentSlotDecision.FanOut f =>
        [
            new("FanOut → "), new(string.Join(", ", f.Branches.Select(b => b.Node).Distinct(StringComparer.Ordinal)), true),
            new($" ×{f.Branches.Count} ({string.Join(", ", f.Branches.Select(b => b.Name))}), join at "), new(f.Join, true),
        ],
        AgentSlotDecision.Delay { For: { } asked } d => [new("Delay → "), new(d.Next, true), new($" after {Requested(asked)}")],
        AgentSlotDecision.Delay d => [new("Delay → "), new(d.Next, true), new(Asked(slot, d.Until) is { } after ? $" after {after}" : $" at {Date(d.Until)}")],
        AgentSlotDecision.Suspend s when Deadline(s.Deadline) is { } t =>
        [
            new("Suspend for signal "), new(s.Signal, true), new(Asked(slot, t) is { } timeout ? $", timeout {timeout}" : $", timeout at {Date(t)}"),
        ],
        AgentSlotDecision.Suspend s => [new("Suspend for signal "), new(s.Signal, true), new(", no timeout")],
        AgentSlotDecision.Propose p => [new("Effect "), new(p.Effect, true), new(", then → "), new(p.Next, true)],
        AgentSlotDecision.StartChild c => [new("StartChild "), new(c.Agent, true), new(", then → "), new(c.Next, true)],
        AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Succeeded } g => [new("governed step dispatched, then → "), new(g.Next, true)],
        AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Denied } g => [new($"denied: {g.Reason}, then → "), new(g.Next, true)],
        AgentSlotDecision.Govern g => [new($"outcome unknown: {g.Reason}, then → "), new(g.Next, true)],
        AgentSlotDecision.AwaitApproval a when Deadline(a.Deadline) is null => [new("asked for an approval of "), new(a.Effect, true)],
        AgentSlotDecision.AwaitApproval a =>
        [
            new("asked for an approval of "), new(a.Effect, true),
            new(Asked(slot, a.Deadline) is { } expires ? $", expires after {expires}" : $", until {Date(a.Deadline)}"),
        ],
        AgentSlotDecision.Fork f => [new($"pass-through slot appended {f.Branches.Count} {(f.Branches.Count == 1 ? "branch" : "branches")} and the join")],
        AgentSlotDecision.Release r => [new("released the delay: "), new(r.Next, true), new($" runs at {Date(r.Until)}")],
        AgentSlotDecision.WaitOn { ChildRunId: { } child } => [new("waits for child run "), new(Short(child), true)],
        AgentSlotDecision.WaitOn w => [new("waits for signal "), new(w.Signal ?? "", true)],
        AgentSlotDecision.Hold { Reason: AgentWaitReason.Quarantined } => [new("held by a quarantine before its work started")],
        AgentSlotDecision.Hold { Reason: AgentWaitReason.Paused } => [new("paused by a disable before its work started")],
        AgentSlotDecision.Hold => [new("held: a budget is too low for the effect")],
        AgentSlotDecision.End { NodeRan: true } e => [new($"ran, {NotKept(e)}")],
        AgentSlotDecision.End e => [new($"ended the run {e.Status}: {string.Join(" ", e.Reasons)}")],
        AgentSlotDecision.RollOver r => [new("rolled over into segment "), new(Short(r.Segment), true)],
        _ => slot.Status switch
        {
            AgentSlotStatus.Failed => [new("no decision committed: its job failed")],
            AgentSlotStatus.Cancelled => [new("cancelled before a decision committed")],
            AgentSlotStatus.Running => [new("running")],
            AgentSlotStatus.Retrying => [new("retrying")],
            AgentSlotStatus.Queued => [new("queued")],
            _ => [new("-")],
        },
    };

    public static string NotKept(AgentSlotDecision.End end) => $"but the run was {end.Status.ToString().ToLowerInvariant()}, so its result was not kept";

    private static string? Asked(AgentSlotView slot, DateTimeOffset deadline)
    {
        if (slot.EndedAt is not { } committed)
        {
            return null;
        }
        return RequestedRounded(deadline - committed);
    }

    public static string Took(AgentSlotView slot, AgentRun run, DateTimeOffset now)
    {
        var from = slot.Kind == AgentSlotKind.Governed ? slot.QueuedAt : slot.StartedAt;
        return slot switch
        {
            { EndedAt: { } ended } => from is { } start ? Duration(ended - start) : "-",
            _ when (from ?? slot.QueuedAt) is { } start => run.EndedAt is { } runEnded ? Duration(runEnded - start) : Elapsed(now - start) + "…",
            { Status: AgentSlotStatus.Running } => "running…",
            { Status: AgentSlotStatus.Retrying } => "retrying…",
            _ => "…",
        };
    }

    public static string ApprovalLine(StepEntry.ApprovalWait wait, DateTimeOffset now)
    {
        var deadline = Deadline(wait.Request.Deadline);
        if (wait.AnsweredAt is not { } answered)
        {
            if (deadline is { } passed && passed <= now)
            {
                return wait.Since is { } from ? $"waited {RequestedRounded(passed - from)} for approval · expired" : "waited for approval · expired";
            }
            var waiting = wait.Since is { } since ? $"waiting {Elapsed(now - since)} for approval" : "waiting for approval";
            return deadline is { } expires ? $"{waiting} · expires in {Remaining(expires - now)}" : waiting;
        }
        var waited = wait.Since is { } asked ? $"waited {Duration(answered - asked)} for approval" : "waited for approval";
        var how = wait.Outcome switch
        {
            { Decision: AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Succeeded } } => "approved",
            { Decision: AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Denied } } => "denied",
            { Decision: AgentSlotDecision.Govern } => "outcome unknown",
            { Decision: AgentSlotDecision.Refuse } => "refused: node missing",
            { Status: AgentSlotStatus.Running or AgentSlotStatus.Retrying } => "deciding",
            { } outcome => Stopped(outcome),
            null => wait.Decider?.Decision is AgentSlotDecision.Hold hold ? Held(hold.Reason) : null,
        };
        return how is null ? waited : $"{waited} · {how}";
    }

    public static string HoldLine(StepEntry.HoldNote hold, AgentControlMatch? match, DateTimeOffset now)
    {
        var resumed = hold.Resumed;
        var ended = resumed?.StartedAt ?? resumed?.EndedAt;
        var held = hold.Slot.EndedAt is { } since ? $" {(ended is { } until ? Duration(until - since) : Elapsed(now - since))}" : "";
        var by = match is { } m && m.ControlId == hold.ControlId
            ? $"{m.Verb} {Scope(m.Scope)}"
            : hold.ControlId is { } id ? $"{(hold.Reason == AgentWaitReason.Quarantined ? "quarantine" : "disable")} {Short(id)}" : null;
        var line = hold.Reason switch
        {
            AgentWaitReason.BudgetExhausted => $"held{held}: a budget is too low for the effect",
            AgentWaitReason.Paused => $"paused{held} by {by}",
            _ => $"held{held} by {by}",
        };
        return resumed is not null && Stopped(resumed) is { } how ? $"{line} · {how}" : line;
    }

    public static string DelayLine(StepEntry.DelayNote delay, DateTimeOffset now)
    {
        var from = delay.Asked?.EndedAt ?? delay.Slot.EndedAt ?? delay.Slot.QueuedAt;
        if (delay.Resumed is { } resumed && Stopped(resumed) is { } how && (resumed.StartedAt ?? resumed.EndedAt) is { } stopped)
        {
            return from is { } start ? $"delayed {Duration(stopped - start)} · {how}" : $"delayed · {how}";
        }
        if (delay.Until > now)
        {
            return $"delayed until {Clock(delay.Until)} (in {Remaining(delay.Until - now)})";
        }
        return (delay.Asked?.Decision, from) switch
        {
            (AgentSlotDecision.Delay { For: { } given }, _) => $"delay {Requested(given)} requested",
            (_, { } asked) => $"delay {RequestedRounded(delay.Until - asked)} requested",
            _ => "delayed",
        };
    }

    private static string? Stopped(AgentSlotView slot) => slot switch
    {
        { Decision: AgentSlotDecision.End end } => $"run {end.Status.ToString().ToLowerInvariant()}",
        { Decision: null, Status: AgentSlotStatus.Cancelled } => "cancelled",
        { Decision: null, Status: AgentSlotStatus.Failed } => "failed",
        _ => null,
    };

    private static string Held(AgentWaitReason reason) => reason switch
    {
        AgentWaitReason.Quarantined => "held by a quarantine",
        AgentWaitReason.Paused => "paused by a disable",
        _ => "held by a budget",
    };

    public static string SignalLine(string signal, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now) => (from, to) switch
    {
        ({ } start, { } end) => $"waited {Duration(end - start)} for signal {signal}",
        ({ } start, null) => $"waiting {Elapsed(now - start)} for signal {signal}",
        (null, { }) => $"waited for signal {signal}",
        _ => $"waits for signal {signal}",
    };

    public static string ChildLine(StepEntry.ChildRun child) => $"child run {child.Agent ?? Short(child.ChildRunId)}";

    public static string Wall(StepEntry.FanOut fanOut, DateTimeOffset now) => fanOut switch
    {
        { Start: { } start, End: { } end } => Duration(end - start),
        { Start: { } start } => Elapsed(now - start),
        _ => "-",
    };

    public static IReadOnlyList<double> LaneWidths(StepEntry.FanOut fanOut, DateTimeOffset now)
    {
        var settled = fanOut.Lanes.Select(l => l.End).Append(new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero)).Max();
        var until = fanOut.End ?? settled!.Value;
        var wall = fanOut.Start is { } start ? until - start : TimeSpan.Zero;
        return
        [
            .. fanOut.Lanes.Select(l => wall > TimeSpan.Zero && l.Start is { } from
                ? Math.Round(Math.Clamp(((l.End ?? until) - from) / wall * 100, 4, 100), 1)
                : 100),
        ];
    }

    public static string Scope(AgentControlScope scope) => scope.Kind switch
    {
        ControlScopeKind.Attribute => $"{scope.Key}={scope.Value}",
        _ when Guid.TryParse(scope.Value, out var id) => $"{scope.Key} {Short(id)}",
        _ => $"{scope.Key} {scope.Value}",
    };
}
