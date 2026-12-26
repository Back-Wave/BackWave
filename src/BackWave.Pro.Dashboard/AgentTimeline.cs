using BackWave.Pro.Agents;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

internal enum MarkKind
{
    Queue,

    Run,

    Wait,

    Span,

    Tick,
}

internal sealed record TimelineMark(MarkKind Kind, double Left, double Width, string Tone, bool Open)
{
    public double Room { get; init; } = Width;
}

internal enum LineKind
{
    Root,

    Step,

    Group,

    Wait,

    Child,
}

internal enum LineIcon
{
    None,

    Gate,

    Branch,

    Child,

    Clock,

    Hand,

    Pause,

    Snow,
}

internal abstract record TimelineRow
{
    private TimelineRow()
    {
    }

    public sealed record Line(LineKind Kind, string Name, int Depth) : TimelineRow
    {
        public string? Sub { get; init; }

        public string? Chip { get; init; }

        public string Took { get; init; } = "";

        public string Tone { get; init; } = "navy";

        public LineIcon Icon { get; init; }

        public Guid? Select { get; init; }

        public Guid? ChildRun { get; init; }

        public IReadOnlyList<TimelineMark> Marks { get; init; } = [];

        public IEnumerable<TimelineMark> MarksWaitsUnderneath => Marks.OrderBy(m => m.Kind != MarkKind.Wait);

        public string Title { get; init; } = "";

        public bool NoTiming { get; init; }
    }

    public sealed record Segment(int Number, Guid Workflow) : TimelineRow;

    public sealed record Earlier(int Slots) : TimelineRow;
}

internal sealed record BreakLabel(double From, double To, string Text, string Title);

internal sealed record TimelineView(AgentTimeScale Scale, TimelineRow.Line Root, IReadOnlyList<TimelineRow> Rows)
{
    public IReadOnlyList<BreakLabel> BreakLabels { get; init; } = [];

    public string? Purged { get; init; }

    public string? HistoryNote { get; init; }

    public SlotWait? Waiting { get; init; }

    public InspectorView? Inspector { get; init; }
}

internal static class AgentTimeline
{
    public const double MinLabelGap = 20;

    public static IReadOnlyList<BreakLabel> BreakLabelsOf(IReadOnlyList<TimeBreak> breaks)
    {
        var clusters = new List<List<TimeBreak>>();
        foreach (var gap in breaks)
        {
            if (clusters is [.., [.., var last] cluster] && Centre(gap) - Centre(last) < MinLabelGap)
            {
                cluster.Add(gap);
            }
            else
            {
                clusters.Add([gap]);
            }
        }
        return [.. clusters.Select(LabelOf)];

        static double Centre(TimeBreak gap) => (gap.X + Right(gap)) / 2;
    }

    private static double Right(TimeBreak gap) => gap.Open ? 100 : gap.X + gap.Width;

    private static BreakLabel LabelOf(List<TimeBreak> cluster)
    {
        var durations = cluster.Select(g => g.Open ? Elapsed(g.To - g.From) + "…" : Duration(g.To - g.From)).ToList();
        var (from, to) = (cluster[0].X, Right(cluster[^1]));
        if (cluster.Count == 1)
        {
            return new BreakLabel(from, to, durations[0], $"{durations[0]} idle, compressed");
        }
        var text = durations.Distinct().Count() == 1
            ? $"{cluster.Count} × {durations[0]}"
            : $"{cluster.Count} gaps";
        return new BreakLabel(from, to, text, $"{cluster.Count} idle gaps, compressed: {string.Join(", ", durations)}");
    }

    public static double RoomOf(TimelineMark wait, IEnumerable<TimelineMark> waits, IReadOnlyList<TimeBreak> breaks, double now)
    {
        const double Tolerance = 1e-9;
        var end = wait.Left + wait.Width;
        var laterWaitStarts = waits.Where(w => w.Left > wait.Left && w.Left >= end - Tolerance).Select(w => w.Left);
        var laterBreakStarts = breaks.Where(b => b.X >= end - Tolerance).Select(b => b.X);
        var touchedBreakEnds = breaks.Where(b => b.X + b.Width > wait.Left + Tolerance).Select(b => b.X + b.Width);
        var stop = laterWaitStarts.Concat(laterBreakStarts).Concat(touchedBreakEnds).Append(now).Min();
        return Math.Max(wait.Width, stop - wait.Left);
    }

    public static string? HistoryNote(bool recordingDisabled, bool storeReadsHistory) => (recordingDisabled, storeReadsHistory) switch
    {
        (true, _) => "Start times are unknown: this host records no job history, so each step shows only when it ended.",
        (false, false) => "Start times are unknown: this host's job store does not read job history in batches, so each step shows only when it ended.",
        _ => null,
    };

    public static TimelineView Build(
        AgentRun run, IReadOnlyList<AgentSlotView> slots, IReadOnlyList<StepEntry> entries, IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>> attempts,
        AgentControlMatch? hold, DateTimeOffset now, bool compress, bool showSystem)
        => new Builder(run, slots, attempts, hold, now, showSystem).Build(entries, compress);

    private readonly record struct TimeMark(MarkKind Kind, DateTimeOffset From, DateTimeOffset To, string Tone, bool Open);

    private sealed class Builder
    {
        private readonly AgentRun _run;
        private readonly IReadOnlyList<AgentSlotView> _slots;
        private readonly IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>> _attempts;
        private readonly AgentControlMatch? _hold;
        private readonly DateTimeOffset _now;
        private readonly bool _showSystem;
        private readonly DateTimeOffset _open;
        private readonly bool _ended;
        private readonly Dictionary<Guid, int> _index = [];
        private readonly HashSet<Guid> _queuedBehindWait = [];
        private readonly List<(TimelineRow Row, Guid? Segment, IReadOnlyList<TimeMark> Marks)> _rows = [];
        private readonly List<TimeSpanOf> _busy = [];
        private readonly List<TimeSpanOf> _drawn = [];

        public Builder(
            AgentRun run, IReadOnlyList<AgentSlotView> slots, IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>> attempts, AgentControlMatch? hold,
            DateTimeOffset now, bool showSystem)
        {
            _run = run;
            _slots = slots;
            _attempts = attempts;
            _hold = hold;
            _now = now;
            _showSystem = showSystem;
            _ended = run.EndedAt is not null;
            _open = run.EndedAt ?? now;
            var last = new Dictionary<string, AgentSlotView>(StringComparer.Ordinal);
            for (var i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                _index[slot.ExecutionId] = i;
                if (last.TryGetValue(slot.Branch ?? "", out var before)
                    && (IsWaitSlot(before) || before.Decision is AgentSlotDecision.AwaitApproval or AgentSlotDecision.Fork))
                {
                    _queuedBehindWait.Add(slot.ExecutionId);
                }
                last[slot.Branch ?? ""] = slot;
            }
        }

        public TimelineView Build(IReadOnlyList<StepEntry> entries, bool compress)
        {
            foreach (var entry in entries)
            {
                Add(entry);
            }

            var known = _rows.SelectMany(r => r.Marks).SelectMany(m => (DateTimeOffset[])[m.From, m.To]).ToList();
            var firstKept = _run.Segments is not [var first, ..] || _slots.Any(s => s.Segment == first);
            var start = firstKept && entries is not [StepEntry.Earlier, ..]
                ? known.Append(_run.StartedAt).Min()
                : known.Count > 0 ? known.Min() : _run.StartedAt;
            var end = known.Append(_open).Max();
            var waitSpans = _rows.SelectMany(r => r.Marks).Where(m => m.Kind == MarkKind.Wait).Select(m => new TimeSpanOf(m.From, m.To)).ToList();
            var openWait = !_ended && _rows.SelectMany(r => r.Marks).Any(m => m.Kind == MarkKind.Wait && m.Open);
            var scale = AgentTimeScale.Of(start, end, _busy, compress, openEnd: !_ended, waitSpans.Concat(_drawn), openWait, waitSpans);

            var placed = _rows.Select(r => r.Marks.Select(m => Place(scale, m)).ToList()).ToList();
            var waits = placed.SelectMany(m => m).Where(m => m.Kind == MarkKind.Wait).ToList();
            var rows = new List<TimelineRow>(_rows.Count);
            Guid? segment = null;
            for (var i = 0; i < _rows.Count; i++)
            {
                var (row, rowSegment, _) = _rows[i];
                if (_run.Segments.Count > 1 && rowSegment is { } at && at != segment)
                {
                    segment = at;
                    rows.Add(new TimelineRow.Segment(SegmentNumber(at), at));
                }
                rows.Add(row is TimelineRow.Line line
                    ? line with { Marks = [.. placed[i].Select(m => m.Kind == MarkKind.Wait ? m with { Room = RoomOf(m, waits, scale.Breaks, scale.EndX) } : m)] }
                    : row);
            }

            var root = new TimelineRow.Line(LineKind.Root, _run.Agent, 0)
            {
                Sub = $"run {Short(_run.RunId)}",
                Took = _run.EndedAt is { } ended ? Duration(ended - _run.StartedAt) : Elapsed(_now - _run.StartedAt) + "…",
                Tone = AgentRunMarkup.Tone(_run.Status),
                Marks = [new TimelineMark(MarkKind.Span, 0, scale.EndX, "", Open: !_ended)],
                Title = $"{_run.Agent} · run {_run.RunId:D} · started {Clock(_run.StartedAt)} · ended {(_run.EndedAt is { } closed ? Clock(closed) : "not yet")}",
            };
            return new TimelineView(scale, root, rows) { Purged = Purged(), BreakLabels = BreakLabelsOf(scale.Breaks) };
        }

        private static TimelineMark Place(AgentTimeScale scale, TimeMark mark)
            => new(mark.Kind, scale.X(mark.From), mark.Kind == MarkKind.Tick ? 0 : scale.Width(mark.From, mark.To), mark.Tone, mark.Open);

        private void Add(StepEntry entry)
        {
            switch (entry)
            {
                case StepEntry.Step step:
                    AddSlot(step.Slot, 0);
                    if (step.Slot.Decision is AgentSlotDecision.Suspend suspend)
                    {
                        AddSignalWait(step.Slot, suspend.Signal);
                    }
                    break;
                case StepEntry.FanOut fan:
                    AddFanOut(fan);
                    break;
                case StepEntry.ApprovalWait approval:
                    Busy(approval.Asked);
                    AddWait(
                        approval.Asked.Segment, AgentSlotText.ApprovalLine(approval, _now), LineIcon.Hand, "amber", approval.Since,
                        approval.AnsweredAt);
                    break;
                case StepEntry.HoldNote note:
                    AddHold(note, 0);
                    break;
                case StepEntry.ChildRun child:
                    AddChild(child);
                    break;
                case StepEntry.DelayNote delay:
                    AddWait(
                        delay.Slot.Segment, AgentSlotText.DelayLine(delay, _now), LineIcon.Clock, "amber",
                        delay.Asked?.EndedAt ?? delay.Slot.EndedAt ?? delay.Slot.QueuedAt, Resumed(delay.Resumed));
                    break;
                case StepEntry.Earlier earlier:
                    _rows.Add((new TimelineRow.Earlier(earlier.Slots), null, []));
                    break;
            }
        }

        private void AddSlot(AgentSlotView slot, int depth)
        {
            var look = AgentRunMarkup.Look(slot);
            var line = new TimelineRow.Line(LineKind.Step, AgentRunExecution.Name(slot), depth)
            {
                Sub = Sub(slot),
                Chip = slot.Branch,
                Took = AgentSlotText.Took(slot, _run, _now),
                Tone = look.Tone,
                Icon = slot.Kind == AgentSlotKind.Governed ? LineIcon.Gate : LineIcon.None,
                Select = slot.ExecutionId,
                Title = $"{AgentRunExecution.Name(slot)}{(slot.Branch is { } branch ? $" [{branch}]" : "")} · {What(slot)} · {Title(slot)}",
                NoTiming = slot is { QueuedAt: null, StartedAt: null, EndedAt: null },
            };
            Busy(slot);
            var marks = Marks(slot);
            if (!IsWaitSlot(slot))
            {
                _drawn.AddRange(marks.Where(m => m.Kind is MarkKind.Queue or MarkKind.Run).Select(m => new TimeSpanOf(m.From, m.To)));
            }
            _rows.Add((line, slot.Segment, marks));
        }

        private void AddFanOut(StepEntry.FanOut fan)
        {
            Busy(fan.Fork);
            var marks = fan.Start is { } start
                ? (IReadOnlyList<TimeMark>)[new TimeMark(MarkKind.Span, start, fan.End ?? _open, "", Open: fan.End is null && !_ended)]
                : [];
            var line = new TimelineRow.Line(LineKind.Group, "fan-out", 0)
            {
                Sub = $"{fan.Lanes.Count} {(fan.Lanes.Count == 1 ? "branch" : "branches")} → join {fan.Join}",
                Took = AgentSlotText.Wall(fan, _now),
                Icon = LineIcon.Branch,
                Title = $"fan-out of {fan.Lanes.Count} · join {fan.Join} · "
                    + (fan.Start is { } from ? $"started {Clock(from)} · ended {(fan.End is { } to ? Clock(to) : "not yet")}" : "no timing"),
                NoTiming = fan.Start is null,
            };
            _rows.Add((line, fan.Fork.Segment, marks));
            foreach (var lane in fan.Lanes)
            {
                for (var i = 0; i < lane.Slots.Count; i++)
                {
                    var slot = lane.Slots[i].Slot;
                    if (_showSystem || !slot.PassesThrough())
                    {
                        AddSlot(slot, 1);
                    }
                    if (slot.Decision is AgentSlotDecision.Hold hold)
                    {
                        AddHold(new StepEntry.HoldNote(slot, hold.Reason, hold.ControlId, i + 1 < lane.Slots.Count ? lane.Slots[i + 1].Slot : null), 1);
                    }
                }
            }
        }

        private void AddHold(StepEntry.HoldNote note, int depth)
        {
            var match = _hold is { } held && held.ControlId == note.ControlId ? held : null;
            AddWait(
                note.Slot.Segment, AgentSlotText.HoldLine(note, match, _now),
                note.Reason switch { AgentWaitReason.Paused => LineIcon.Pause, AgentWaitReason.Quarantined => LineIcon.Snow, _ => LineIcon.Clock },
                note.Reason == AgentWaitReason.Paused ? "amber" : "red", note.Slot.EndedAt, Resumed(note.Resumed), depth);
        }

        private void AddChild(StepEntry.ChildRun child)
        {
            var last = _index[child.Slot.ExecutionId];
            while (last + 1 < _slots.Count && _slots[last + 1].Decision is AgentSlotDecision.WaitOn { ChildRunId: var again } && again == child.ChildRunId)
            {
                last++;
            }
            var from = child.Slot.EndedAt;
            var to = Resumed(After(last, child.Slot.Branch));
            var line = new TimelineRow.Line(LineKind.Child, AgentSlotText.ChildLine(child), 0)
            {
                Sub = Short(child.ChildRunId),
                Took = WaitTook(from, to),
                Tone = "wave",
                Icon = LineIcon.Child,
                Select = child.Slot.ExecutionId,
                ChildRun = child.ChildRunId,
                Title = WaitTitle(AgentSlotText.ChildLine(child), from, to),
                NoTiming = from is null,
            };
            _rows.Add((line, child.Slot.Segment, WaitMarks(from, to, "amber")));
        }

        private void AddSignalWait(AgentSlotView suspended, string signal)
        {
            var at = _index[suspended.ExecutionId];
            AgentSlotView? resumed = null;
            for (var j = at + 1; j < _slots.Count; j++)
            {
                if (_slots[j].Branch == suspended.Branch && _slots[j].Decision is not AgentSlotDecision.WaitOn { Signal: not null })
                {
                    resumed = _slots[j];
                    break;
                }
            }
            var from = suspended.EndedAt;
            var to = Resumed(resumed) ?? (_ended && from is not null ? _open : null);
            AddWait(suspended.Segment, AgentSlotText.SignalLine(signal, from, to, _now), LineIcon.Clock, "amber", from, to);
        }

        private void AddWait(Guid segment, string label, LineIcon icon, string tone, DateTimeOffset? from, DateTimeOffset? to, int depth = 0)
        {
            var line = new TimelineRow.Line(LineKind.Wait, label, depth)
            {
                Took = WaitTook(from, to),
                Tone = tone,
                Icon = icon,
                Title = WaitTitle(label, from, to),
                NoTiming = from is null,
            };
            _rows.Add((line, segment, WaitMarks(from, to, tone)));
        }

        private IReadOnlyList<TimeMark> WaitMarks(DateTimeOffset? from, DateTimeOffset? to, string tone)
            => from is { } start ? [new TimeMark(MarkKind.Wait, start, Later(start, to ?? _open), tone, Open: to is null && !_ended)] : [];

        private string WaitTook(DateTimeOffset? from, DateTimeOffset? to) => (from, to) switch
        {
            ({ } start, { } end) => Duration(end - start),
            ({ } start, null) => _ended ? Duration(_open - start) : Elapsed(_now - start) + "…",
            _ => "-",
        };

        private static string WaitTitle(string label, DateTimeOffset? from, DateTimeOffset? to)
            => from is { } start ? $"{label} · from {Clock(start)} · until {(to is { } end ? Clock(end) : "now")}" : $"{label} · no timing";

        private static DateTimeOffset? Resumed(AgentSlotView? resumed) => resumed?.StartedAt ?? resumed?.EndedAt;

        private static bool IsWaitSlot(AgentSlotView slot)
            => slot.Decision is AgentSlotDecision.Release or AgentSlotDecision.WaitOn or AgentSlotDecision.Hold;

        private AgentSlotView? After(int index, string? branch)
        {
            for (var j = index + 1; j < _slots.Count; j++)
            {
                if (_slots[j].Branch == branch)
                {
                    return _slots[j];
                }
            }
            return null;
        }

        private IReadOnlyList<TimeMark> Marks(AgentSlotView slot)
        {
            var marks = new List<TimeMark>();
            var waiter = _queuedBehindWait.Contains(slot.ExecutionId);
            if (slot.StartedAt is not { } started)
            {
                if (slot.EndedAt is { } ended)
                {
                    marks.Add(new TimeMark(MarkKind.Tick, ended, ended, AgentRunMarkup.Look(slot).Tone, Open: false));
                }
                else if (!waiter && slot.QueuedAt is { } queued && slot.IsOpen())
                {
                    marks.Add(new TimeMark(MarkKind.Queue, queued, Later(queued, _open), "", Open: !_ended));
                }
                return marks;
            }
            if (!waiter && slot.QueuedAt is { } since && since < started)
            {
                marks.Add(new TimeMark(MarkKind.Queue, since, started, "", Open: false));
            }
            if (Tries(slot) is { } tries)
            {
                for (var i = 0; i < tries.Count; i++)
                {
                    var attempt = tries[i];
                    if (i > 0 && tries[i - 1].Ended is { } backoff && backoff < attempt.Started)
                    {
                        marks.Add(new TimeMark(MarkKind.Wait, backoff, attempt.Started, "amber", Open: false));
                    }
                    var tone = attempt.Outcome == AttemptOutcome.Succeeded ? AgentRunMarkup.Look(slot).Tone : AgentRunMarkup.Tone(attempt.Outcome);
                    marks.Add(new TimeMark(
                        MarkKind.Run, attempt.Started, Later(attempt.Started, attempt.Ended ?? _open), tone, Open: attempt.Ended is null && !_ended));
                }
                return marks;
            }
            marks.Add(new TimeMark(
                MarkKind.Run, started, Later(started, slot.EndedAt ?? _open), AgentRunMarkup.Look(slot).Tone, Open: slot.EndedAt is null && !_ended));
            return marks;
        }

        private void Busy(AgentSlotView slot)
        {
            if (IsWaitSlot(slot))
            {
                return;
            }
            var from = _queuedBehindWait.Contains(slot.ExecutionId) ? slot.StartedAt : slot.QueuedAt ?? slot.StartedAt;
            if (from is { } start)
            {
                var end = Later(start, slot.EndedAt ?? (slot.IsOpen() ? _open : start));
                if (Tries(slot) is not { } tries)
                {
                    _busy.Add(new TimeSpanOf(start, end));
                    return;
                }
                _busy.AddRange(AttemptsWithoutBackoffs(start, end, tries));
            }
            else if (slot.EndedAt is { } ended)
            {
                _busy.Add(new TimeSpanOf(ended, ended));
            }
        }

        private IReadOnlyList<AttemptRow>? Tries(AgentSlotView slot)
            => slot.Attempts > 1 && _attempts.TryGetValue(slot.ExecutionId, out var tries) && tries.Count > 0 ? tries : null;

        private static IEnumerable<TimeSpanOf> AttemptsWithoutBackoffs(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<AttemptRow> tries)
        {
            var next = start;
            for (var i = 0; i < tries.Count; i++)
            {
                var to = i + 1 < tries.Count ? Later(next, tries[i].Ended ?? end) : end;
                yield return new TimeSpanOf(next, to);
                next = i + 1 < tries.Count ? Later(to, tries[i + 1].Started) : to;
            }
        }

        private static DateTimeOffset Later(DateTimeOffset from, DateTimeOffset to) => to < from ? from : to;

        private string Title(AgentSlotView slot)
        {
            if (slot is { QueuedAt: null, StartedAt: null, EndedAt: null })
            {
                return "no timing";
            }
            var parts = new List<string>();
            if (slot.QueuedAt is null && slot.StartedAt is null)
            {
                parts.Add("start time unknown");
            }
            else
            {
                parts.Add($"queued {Clock(slot.QueuedAt)}");
                parts.Add($"started {Clock(slot.StartedAt)}");
            }
            parts.Add($"ended {(slot.EndedAt is { } ended ? Clock(ended) : "not yet")}");
            parts.Add($"took {AgentSlotText.Took(slot, _run, _now)}");
            parts.Add($"{slot.Attempts} {(slot.Attempts == 1 ? "attempt" : "attempts")}");
            return string.Join(" · ", parts);
        }

        private static string Sub(AgentSlotView slot) => slot.Attempts > 1 ? $"{slot.Attempts} attempts" : What(slot);

        private static string What(AgentSlotView slot)
            => slot switch
            {
                { Kind: AgentSlotKind.Governed, Decision: AgentSlotDecision.AwaitApproval } => "governed step · asked for approval",
                { Kind: AgentSlotKind.Governed, Decision: AgentSlotDecision.Govern { Outcome: var outcome } } => $"governed step · {outcome}",
                { Kind: AgentSlotKind.Governed } => "governed step",
                { Decision: AgentSlotDecision.Propose } => "Effect",
                { Decision: { } decision } => decision.GetType().Name,
                _ => slot.Status.ToString(),
            };

        private int SegmentNumber(Guid segment)
        {
            var index = _run.Segments.ToList().IndexOf(segment);
            return index >= 0 ? index + 1 : 1;
        }

        private string? Purged()
        {
            var kept = _slots.Select(s => s.Segment).ToHashSet();
            var purged = _run.Segments.Select((segment, i) => (segment, Number: i + 1)).Where(p => !kept.Contains(p.segment)).Select(p => p.Number).ToList();
            if (purged.Count == 0 || kept.Count == 0)
            {
                return null;
            }
            var ranges = new List<string>();
            for (var i = 0; i < purged.Count;)
            {
                var j = i;
                while (j + 1 < purged.Count && purged[j + 1] == purged[j] + 1)
                {
                    j++;
                }
                ranges.Add(i == j ? $"{purged[i]}" : $"{purged[i]}-{purged[j]}");
                i = j + 1;
            }
            return $"{(purged.Count == 1 ? "segment" : "segments")} {string.Join(", ", ranges)} purged by retention · their steps are not shown";
        }
    }
}
