using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard;

internal enum MeterTone
{
    Green,

    Amber,

    Red,
}

internal sealed record Meter(string Label, string Unit, string Mode, long Consumed, long? Limit, long Reserved, double? Percent, MeterTone Tone)
{
    public string? Holds { get; init; }

    public bool Over => Limit is { } limit && Consumed > limit;

    public double FillPercent => Over ? 100 : Math.Clamp(Percent ?? 0, 0, 100);

    public double ReservedPercent => Limit is > 0 and var limit ? Math.Clamp(Reserved * 100d / limit, 0, 100 - FillPercent) : 0;
}

internal enum DiffKind
{
    Same,

    Added,

    Removed,

    Changed,
}

internal sealed record DiffRow(string Key, DiffKind Kind, string? Before, string? After);

internal enum AttemptOutcome
{
    Running,

    Succeeded,

    Failed,

    Cancelled,

    Interrupted,
}

internal sealed record AttemptRow(int Number, AttemptOutcome Outcome, DateTimeOffset Started, DateTimeOffset? Ended, string? FailureDetail);

internal static class AgentRunText
{
    private const double RequestedSnapSeconds = 3;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Pretty = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    public static string Duration(TimeSpan? span)
    {
        if (span is not { } value)
        {
            return "-";
        }
        var ms = Math.Max(0, value.TotalMilliseconds);
        if (Math.Round(ms, MidpointRounding.AwayFromZero) < 1000)
        {
            return $"{Math.Round(ms, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} ms";
        }
        var s = ms / 1000;
        if (s < 9.95)
        {
            return $"{Math.Round(s, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture)} s";
        }
        var seconds = (long)Math.Round(s, MidpointRounding.AwayFromZero);
        if (seconds < 60)
        {
            return $"{seconds} s";
        }
        var (m, rs) = (seconds / 60, seconds % 60);
        if (m < 60)
        {
            return rs == 0 ? $"{m}m" : $"{m}m {rs}s";
        }
        var (h, rm) = (m / 60, m % 60);
        if (h < 48)
        {
            return rm == 0 ? $"{h}h" : $"{h}h {rm}m";
        }
        return h % 24 == 0 ? $"{h / 24}d" : $"{h / 24}d {h % 24}h";
    }

    public static string Clock(DateTimeOffset? at)
        => at is { } t ? t.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z" : "-";

    public static string Date(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z";

    public static string Ago(DateTimeOffset at, DateTimeOffset now) => now - at < TimeSpan.FromMinutes(1) ? "just now" : Elapsed(now - at) + " ago";

    public static string Elapsed(TimeSpan span)
        => span < TimeSpan.FromMinutes(1)
            ? Seconds(Math.Floor(Math.Max(0, span.TotalSeconds)))
            : Duration(TimeSpan.FromMinutes(Math.Floor(span.TotalMinutes)));

    public static string Requested(TimeSpan span)
    {
        if (span < TimeSpan.FromSeconds(1))
        {
            return $"{Exact(span.Ticks, TimeSpan.TicksPerMillisecond)} ms";
        }
        if (span < TimeSpan.FromMinutes(1))
        {
            return $"{Exact(span.Ticks, TimeSpan.TicksPerSecond)} s";
        }
        var seconds = span.Ticks % TimeSpan.TicksPerMinute;
        string?[] parts =
        [
            span.Days > 0 ? $"{span.Days}d" : null,
            span.Hours > 0 ? $"{span.Hours}h" : null,
            span.Minutes > 0 ? $"{span.Minutes}m" : null,
            seconds > 0 ? $"{Exact(seconds, TimeSpan.TicksPerSecond)}s" : null,
        ];
        return string.Join(" ", parts.OfType<string>());
    }

    private static string Exact(long ticks, long perUnit) => ((decimal)ticks / perUnit).ToString("0.#######", CultureInfo.InvariantCulture);

    public static string RequestedRounded(TimeSpan span)
    {
        if (span < TimeSpan.FromSeconds(1))
        {
            return Duration(span);
        }
        var seconds = Math.Round(span.TotalSeconds);
        foreach (var unit in (double[])[3600, 60])
        {
            var whole = Math.Round(seconds / unit) * unit;
            if (whole > 0 && Math.Abs(seconds - whole) <= RequestedSnapSeconds)
            {
                return Duration(TimeSpan.FromSeconds(whole));
            }
        }
        return Duration(TimeSpan.FromSeconds(seconds));
    }

    public static string Remaining(TimeSpan span)
    {
        if (Math.Max(1, Math.Ceiling(span.TotalSeconds)) is var seconds and < 60)
        {
            return Seconds(seconds);
        }
        var minutes = Math.Round(span.TotalMinutes, MidpointRounding.AwayFromZero);
        return Duration(minutes < 48 * 60 ? TimeSpan.FromMinutes(minutes) : TimeSpan.FromHours(Math.Round(span.TotalHours, MidpointRounding.AwayFromZero)));
    }

    private static string Seconds(double whole) => $"{whole.ToString(CultureInfo.InvariantCulture)} s";

    public static DateTimeOffset? Deadline(DateTimeOffset? at) => at is { } t && t.UtcDateTime.Year < 9999 ? t : null;

    public static string Short(Guid id) => id.ToString("N")[..8];

    public static string ShortHash(string hash)
    {
        var digits = hash.LastIndexOf(':') + 1;
        return hash.Length - digits <= 12 ? hash : $"{hash[..(digits + 6)]}…{hash[^4..]}";
    }

    public static AgentControlMatch? HoldMatch(
        AgentRun run, AgentControlDecision? decision, IReadOnlyList<AgentControl>? controls = null, IReadOnlyList<AgentSlotView>? slots = null)
    {
        if (HoldingMode(run) is not { } holding || decision is null)
        {
            return null;
        }
        var candidates = decision.Matches.Where(m => m.Mode == holding).ToList();
        if (slots is not null && AgentSteps.HoldingDecision(run, slots) is { ControlId: { } committed })
        {
            return candidates.FirstOrDefault(m => m.ControlId == committed);
        }
        if (controls is null)
        {
            return candidates.Count == 1 ? candidates[0] : null;
        }
        var epochs = controls.ToDictionary(c => c.ControlId, c => c.Epoch);
        return candidates.MinBy(m => (epochs.GetValueOrDefault(m.ControlId, long.MaxValue), m.ControlId));
    }

    public static string HeldRuns(IReadOnlyList<Guid> holdSegments, bool full, AgentRun run, AgentControlMatch match)
    {
        var own = run.Segments.Append(run.RunId).ToHashSet();
        var holdsRun = HoldingMode(run) == match.Mode || holdSegments.Any(own.Contains);
        var runs = holdSegments.Where(s => !own.Contains(s)).Distinct().Count() + (holdsRun ? 1 : 0);
        return runs.ToString(CultureInfo.InvariantCulture) + (full ? "+" : "");
    }

    private static AgentControlMode? HoldingMode(AgentRun run) => run.Wait?.Reason switch
    {
        AgentWaitReason.Quarantined => AgentControlMode.Quarantine,
        AgentWaitReason.Paused => AgentControlMode.Disable,
        _ => null,
    };

    public static string WaitLine(AgentRun run, GraphKey? current, AgentControlMatch? hold, DateTimeOffset now)
    {
        if (run.Status == AgentRunStatus.Failed)
        {
            return run.FailureReason ?? "";
        }
        if (run.Status == AgentRunStatus.Running)
        {
            return current is null ? "running" : $"running {current.Label}";
        }
        if (run.Status != AgentRunStatus.Waiting || run.Wait is not { } wait)
        {
            return "";
        }
        return wait.Reason switch
        {
            AgentWaitReason.Approval => $"approval for {wait.Approval?.Effect ?? current?.Label}" + Deadline(wait.Until) switch
            {
                { } expires when expires <= now => " · expired",
                { } expires => $" · expires in {Remaining(expires - now)}",
                null => "",
            },
            AgentWaitReason.Quarantined => $"quarantined{By(hold)}{Still(wait) ?? " before its next node"}",
            AgentWaitReason.Paused => $"paused by {(hold is null ? "a disable" : $"disable {Short(hold.ControlId)}")}{Still(wait) ?? " on its next node"}",
            AgentWaitReason.Child => wait.ChildRunId is { } child ? $"child run {Short(child)}" : "child run",
            AgentWaitReason.Delay => Deadline(wait.Until) is { } until
                ? $"next {current?.Label ?? "node"} at {Clock(until)}{(until > now ? $" (in {Remaining(until - now)})" : "")}"
                : $"next {current?.Label ?? "node"} after a delay",
            AgentWaitReason.BudgetExhausted => current is GraphKey.Gate gate ? $"a budget is too low for {gate.Effect}" : "a budget is too low for the next effect",
            AgentWaitReason.Signal => $"signal {wait.WaitKey}",
            _ => "",
        };

        static string By(AgentControlMatch? match) => match is null ? "" : $" by {Short(match.ControlId)}";

        static string? Still(AgentWait wait) => wait switch
        {
            { WaitKey: { } signal, Approval: null } => $" · still waits for signal {signal}",
            { Approval: { } approval } => $" · still waits for approval of {approval.Effect}",
            { ChildRunId: { } child } => $" · still waits for child run {Short(child)}",
            _ => null,
        };
    }

    public static Meter BudgetMeter(AgentBudgetView budget, Guid runId, BudgetHold? hold = null)
    {
        var meter = MeterOf(BudgetLabel(budget.Scope, runId), budget.Unit, budget.Mode.ToString(), budget.Consumed, budget.Limit, budget.Reserved);
        return hold is { Bound: { } bound } && hold.Scope == budget.Scope && hold.Unit == budget.Unit
            ? meter with { Tone = MeterTone.Red, Holds = $"{hold.Effect} needs up to {Count(bound)}" }
            : meter;
    }

    public static string BudgetHoldTitle(BudgetHold? hold, AgentBudgetView? budget, Guid runId)
        => hold is { Bound: { } bound } && budget is { Limit: { } limit }
            ? $"Budget exhausted: {BudgetOwner(hold.Scope, runId)} {hold.Unit} budget has {Count(Math.Max(0, limit - budget.Consumed - budget.Reserved))} left; {hold.Effect} needs up to {Count(bound)}"
            : "Budget exhausted: a budget this run draws on is too low for its next effect.";

    private static string BudgetOwner(AgentBudgetScope scope, Guid runId) => scope.Key switch
    {
        "$run" => Guid.TryParse(scope.Value, out var id) && id != runId ? $"run {Short(id)}'s" : "the run's",
        "$definition" => $"agent {scope.Value}'s",
        "$all" => "the global",
        var key => $"the {key}={scope.Value ?? "*"}",
    };

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Count(AgentRunCount count) => Count(count.Count) + (count.AtLeast ? "+" : "");

    public static Meter? NodeExecutionsMeter(AgentRun run) => run.MaxNodeExecutions is { } limit
        ? MeterOf("node executions", "MaxNodeExecutions", "run limit", run.Totals.NodeExecutions, limit, 0)
        : null;

    public static string BudgetLabel(AgentBudgetScope scope, Guid runId) => scope.Key switch
    {
        "$run" => Guid.TryParse(scope.Value, out var id) && id != runId ? $"run {Short(id)}" : "this run",
        "$definition" => $"agent {scope.Value}",
        "$all" => "global",
        var key => $"{key}={scope.Value ?? "*"}",
    };

    private static Meter MeterOf(string label, string unit, string mode, long consumed, long? limit, long reserved)
    {
        double? percent = limit switch
        {
            null => null,
            0 => consumed == 0 ? 100 : null,
            { } most => consumed * 100d / most,
        };
        var tone = percent switch
        {
            _ when consumed > limit => MeterTone.Red,
            >= 90 => MeterTone.Red,
            >= 75 => MeterTone.Amber,
            _ => MeterTone.Green,
        };
        return new Meter(label, unit, mode, consumed, limit, reserved, percent, tone);
    }

    public static IReadOnlyList<DiffRow> StateDiff(AgentSlotView slot, JsonElement? input, JsonElement? output)
        => slot.Kind == AgentSlotKind.Governed || output is null ? [] : Diff(input, output);

    public static IReadOnlyList<DiffRow> Diff(JsonElement? before, JsonElement? after)
    {
        var (a, b) = (MembersOf(before), MembersOf(after));
        var rows = new List<DiffRow>();
        foreach (var key in a.Keys.Concat(b.Keys.Where(k => !a.ContainsKey(k))))
        {
            var (x, y) = (a.TryGetValue(key, out var was) ? Json(was) : null, b.TryGetValue(key, out var now) ? Json(now) : null);
            var kind = (x, y) switch
            {
                (null, _) => DiffKind.Added,
                (_, null) => DiffKind.Removed,
                _ when Serialize(was, Compact) == Serialize(now, Compact) => DiffKind.Same,
                _ => DiffKind.Changed,
            };
            rows.Add(new DiffRow(key, kind, x, y));
        }
        return rows;
    }

    private static OrderedMembers MembersOf(JsonElement? state)
    {
        var members = new OrderedMembers();
        if (state is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
        {
            return members;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            members.Add("$", value);
            return members;
        }
        foreach (var property in value.EnumerateObject())
        {
            members.Add(property.Name, property.Value);
        }
        return members;
    }

    public static string Json(JsonElement value)
    {
        var compact = Serialize(value, Compact);
        return compact.Length > 120 ? Serialize(value, Pretty) : compact;
    }

    private static string Serialize(JsonElement value, JsonSerializerOptions options) => JsonSerializer.Serialize(value, options);

    public static IReadOnlyList<AttemptRow> Attempts(IReadOnlyList<JobTransition> history)
    {
        var ordered = history.OrderBy(t => t.Ordinal).ToList();
        var rows = new List<AttemptRow>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].State != JobState.Leased)
            {
                continue;
            }
            var next = i + 1 < ordered.Count ? ordered[i + 1] : null;
            var outcome = next switch
            {
                null => AttemptOutcome.Running,
                { State: JobState.Succeeded } => AttemptOutcome.Succeeded,
                { State: JobState.Cancelled } => AttemptOutcome.Cancelled,
                { State: JobState.DeadLettered or JobState.Quarantined } => AttemptOutcome.Failed,
                { FailureDetail: not null } => AttemptOutcome.Failed,
                _ => AttemptOutcome.Interrupted,
            };
            rows.Add(new AttemptRow(ordered[i].Attempt, outcome, ordered[i].Timestamp, next?.Timestamp, next?.FailureDetail));
        }
        return rows;
    }

    private sealed class OrderedMembers
    {
        private readonly List<string> _keys = [];
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Keys => _keys;

        public void Add(string key, JsonElement value)
        {
            if (_values.TryAdd(key, value))
            {
                _keys.Add(key);
            }
            else
            {
                _values[key] = value;
            }
        }

        public bool ContainsKey(string key) => _values.ContainsKey(key);

        public bool TryGetValue(string key, out JsonElement value) => _values.TryGetValue(key, out value);
    }
}
