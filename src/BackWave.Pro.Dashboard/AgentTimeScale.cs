namespace BackWave.Pro.Dashboard;

internal readonly record struct TimeSpanOf(DateTimeOffset From, DateTimeOffset To)
{
    public long Ticks => (To - From).Ticks;
}

internal sealed record CrossingWait(long Ticks, IReadOnlyDictionary<int, double> Gaps, long Live)
{
    public double Drawn(double[] targets) => Live + Gaps.Sum(g => g.Value * targets[g.Key]);
}

internal sealed record TimeBreak(DateTimeOffset From, DateTimeOffset To, double X, double Width)
{
    public bool Open { get; init; }
}

internal sealed class AgentTimeScale
{
    public static readonly TimeSpan IdleGap = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan OpenIdleGap = TimeSpan.FromSeconds(1);

    public const double BreakWidth = 5;

    public const double MaxBreakShare = 35;

    public const double MaxEnvelopeShare = 75;

    private const int MaxEnvelopeRounds = 32;

    private readonly double _perTick;

    private AgentTimeScale(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<TimeBreak> breaks, double perTick, double endX)
    {
        Start = start;
        End = end;
        Breaks = breaks;
        _perTick = perTick;
        EndX = endX;
    }

    public DateTimeOffset Start { get; }

    public DateTimeOffset End { get; }

    public IReadOnlyList<TimeBreak> Breaks { get; }

    public double EndX { get; }

    public bool Dense => Breaks.Count * BreakWidth > MaxBreakShare;

    public static AgentTimeScale Of(
        DateTimeOffset start, DateTimeOffset end, IEnumerable<TimeSpanOf> busy, bool compress, bool openEnd = false, IEnumerable<TimeSpanOf>? drawn = null,
        bool openWait = false, IEnumerable<TimeSpanOf>? waits = null)
    {
        end = end < start ? start : end;
        var total = (end - start).Ticks;
        var busySpans = Clip(busy, start, end);
        var drawnSpans = drawn is null ? busySpans : Clip(drawn, start, end);
        var gaps = compress ? Cut(start, end, busySpans, drawnSpans, openEnd, openWait) : [];
        if (total == 0)
        {
            return new AgentTimeScale(start, end, [], 0, 0);
        }
        if (gaps.Count == 0)
        {
            return new AgentTimeScale(start, end, [], 100d / total, 100);
        }
        var live = total - gaps.Sum(g => g.Ticks);
        var open = openEnd && gaps[^1].To == end;
        var (targets, reserve) = live == 0
            ? ([.. gaps.Select(_ => 1d)], open ? 1d : 0)
            : Targets(gaps, InLiveTime(drawnSpans, gaps), live, open, Crossing(waits is null ? [] : Clip(waits, start, end), gaps, openEnd ? end : null));
        var perTick = 100 / (live + (open ? targets.SkipLast(1).Sum() + reserve : targets.Sum()));
        var breaks = new List<TimeBreak>(gaps.Count);
        var x = 0d;
        var cursor = start;
        for (var i = 0; i < gaps.Count; i++)
        {
            x += (gaps[i].From - cursor).Ticks * perTick;
            breaks.Add(new TimeBreak(gaps[i].From, gaps[i].To, x, targets[i] * perTick) { Open = openEnd && gaps[i].To == end });
            x += targets[i] * perTick;
            cursor = gaps[i].To;
        }
        return new AgentTimeScale(start, end, breaks, perTick, open ? Math.Min(100, x) : 100);
    }

    private static (double[] Targets, double Reserve) Targets(List<TimeSpanOf> gaps, List<long> stretches, long live, bool open, List<CrossingWait> crossing)
    {
        var shorter = gaps.Select(g => (double)LongestUpTo(stretches, g.Ticks)).ToArray();
        var ideals = gaps.Select((g, i) => Math.Sqrt(g.Ticks * (shorter[i] > 0 ? shorter[i] : g.Ticks))).ToArray();
        var floors = gaps.Select((g, i) => shorter[i] > 0 || stretches.Count == 0 ? shorter[i] : g.Ticks).ToArray();
        var longest = stretches.Count > 0 ? stretches[^1] : 0d;
        var closed = open ? gaps.Count - 1 : gaps.Count;
        var budget = live * MaxBreakShare / (100 - MaxBreakShare);
        int[] byLength = [.. Enumerable.Range(0, closed).OrderBy(j => gaps[j].Ticks)];
        var level = Level(Total, budget, ideals.Take(closed).Append(budget).Append(longest).Max());
        if (crossing.Count > 0 && Total(level) > Math.Max(live * MaxEnvelopeShare / (100 - MaxEnvelopeShare), PlainTotal(PlainLevel())))
        {
            var plain = PlainLevel();
            return (Plain(plain), open ? Math.Max(longest, plain) : 0);
        }
        return (Raised(level), open ? Math.Max(longest, level) : 0);

        double Total(double at) => Raised(at).Take(closed).Sum() + (open ? Math.Max(longest, at) : 0);
        double[] Plain(double at) => [.. gaps.Select((_, i) => Math.Min(ideals[i], Math.Max(floors[i], at)))];
        double PlainTotal(double at) => Plain(at).Take(closed).Sum() + (open ? Math.Max(longest, at) : 0);
        double PlainLevel() => Level(PlainTotal, budget, ideals.Take(closed).Append(budget).Append(longest).Max());

        double[] Raised(double at)
        {
            var targets = Plain(at);
            var changed = crossing.Count > 0;
            for (var round = 0; changed && round < MaxEnvelopeRounds; round++)
            {
                changed = KeepGapsInLengthOrder(targets);
                CrossingWait? widest = null;
                foreach (var wait in crossing)
                {
                    changed |= MatchTheWidestShorterRival(targets, wait, widest);
                    var drawn = wait.Drawn(targets);
                    widest = widest is null || drawn >= widest.Drawn(targets) ? wait : widest;
                    changed |= WidenLongerGapsTo(targets, wait, drawn);
                }
            }
            return targets;
        }

        bool KeepGapsInLengthOrder(double[] targets)
        {
            var changed = false;
            var running = 0d;
            foreach (var j in byLength)
            {
                running = Math.Max(running, targets[j]);
                changed |= Widen(targets, j, running);
            }
            return changed;
        }

        bool MatchTheWidestShorterRival(double[] targets, CrossingWait wait, CrossingWait? widest)
        {
            var single = Enumerable.Range(0, closed).Where(j => gaps[j].Ticks <= wait.Ticks && !wait.Gaps.ContainsKey(j)).DefaultIfEmpty(-1).MaxBy(j => j < 0 ? 0 : targets[j]);
            var fromSingle = single < 0 ? 0 : targets[single];
            var fromLive = (double)LongestUpTo(stretches, wait.Ticks);
            var fromWait = widest?.Drawn(targets) ?? 0;
            var rivalWidth = Math.Max(fromLive, Math.Max(fromSingle, fromWait));
            var drawn = wait.Drawn(targets);
            if (drawn >= rivalWidth)
            {
                return false;
            }
            IReadOnlyDictionary<int, double> rival = fromLive >= rivalWidth ? new Dictionary<int, double>()
                : widest is not null && fromWait >= fromSingle ? widest.Gaps
                : new Dictionary<int, double> { [single] = 1 };
            var (gap, gain) = wait.Gaps.Where(g => g.Key < closed)
                .Select(g => (g.Key, Gain: g.Value - rival.GetValueOrDefault(g.Key)))
                .OrderByDescending(g => g.Gain).ThenByDescending(g => gaps[g.Key].Ticks).FirstOrDefault();
            return gain > 0 && Widen(targets, gap, targets[gap] + (rivalWidth - drawn) / gain);
        }

        bool WidenLongerGapsTo(double[] targets, CrossingWait wait, double drawn)
        {
            var changed = false;
            for (var j = 0; j < closed; j++)
            {
                if (gaps[j].Ticks >= wait.Ticks && !wait.Gaps.ContainsKey(j))
                {
                    changed |= Widen(targets, j, drawn);
                }
            }
            return changed;
        }

        bool Widen(double[] targets, int at, double to)
        {
            to = Math.Min(to, gaps[at].Ticks);
            if (targets[at] >= to)
            {
                return false;
            }
            targets[at] = to;
            return true;
        }
    }

    private static List<CrossingWait> Crossing(List<TimeSpanOf> waits, List<TimeSpanOf> gaps, DateTimeOffset? openEnd)
    {
        var crossing = new List<CrossingWait>();
        foreach (var wait in waits.Where(w => w.Ticks > 0 && w.To != openEnd))
        {
            var covered = new Dictionary<int, double>();
            var idle = 0L;
            for (var i = 0; i < gaps.Count; i++)
            {
                var overlap = (Min(gaps[i].To, wait.To) - Max(gaps[i].From, wait.From)).Ticks;
                if (overlap > 0)
                {
                    covered[i] = overlap / (double)gaps[i].Ticks;
                    idle += overlap;
                }
            }
            if (covered.Count == 0 || (covered.Count == 1 && idle == wait.Ticks && covered.Values.Single() == 1))
            {
                continue;
            }
            crossing.Add(new CrossingWait(wait.Ticks, covered, wait.Ticks - idle));
        }
        return [.. crossing.OrderBy(w => w.Ticks)];
    }

    private static double Level(Func<double, double> total, double budget, double high)
    {
        if (total(0) >= budget)
        {
            return 0;
        }
        if (total(double.PositiveInfinity) <= budget)
        {
            return double.PositiveInfinity;
        }
        var low = 0d;
        for (var step = 0; step < 100; step++)
        {
            var middle = (low + high) / 2;
            (low, high) = total(middle) <= budget ? (middle, high) : (low, middle);
        }
        return low;
    }

    private static List<long> InLiveTime(List<TimeSpanOf> drawn, List<TimeSpanOf> gaps)
        => [.. drawn.Where(s => s.Ticks > 0 && gaps.All(g => s.To <= g.From || s.From >= g.To)).Select(s => s.Ticks).Order()];

    private static long LongestUpTo(List<long> sorted, long limit)
    {
        var at = sorted.BinarySearch(limit);
        var index = at >= 0 ? at : ~at - 1;
        return index >= 0 ? sorted[index] : 0;
    }

    public double X(DateTimeOffset at)
    {
        if (at <= Start)
        {
            return 0;
        }
        if (at >= End)
        {
            return EndX;
        }
        var x = 0d;
        var cursor = Start;
        foreach (var gap in Breaks)
        {
            if (at <= gap.From)
            {
                break;
            }
            if (at < gap.To)
            {
                return Math.Clamp(gap.X + (at - gap.From).Ticks / (double)(gap.To - gap.From).Ticks * gap.Width, 0, 100);
            }
            x = gap.X + gap.Width;
            cursor = gap.To;
        }
        return Math.Clamp(x + (at - cursor).Ticks * _perTick, 0, 100);
    }

    public double Width(DateTimeOffset from, DateTimeOffset to) => Math.Max(0, X(to) - X(from));

    private static List<TimeSpanOf> Clip(IEnumerable<TimeSpanOf> spans, DateTimeOffset start, DateTimeOffset end)
        => [.. spans.Select(b => new TimeSpanOf(Max(b.From, start), Min(b.To, end))).Where(b => b.From <= b.To).OrderBy(b => b.From)];

    private static List<TimeSpanOf> Cut(DateTimeOffset start, DateTimeOffset end, List<TimeSpanOf> busy, List<TimeSpanOf> drawn, bool openEnd, bool openWait)
    {
        var merged = new List<TimeSpanOf>();
        foreach (var span in busy)
        {
            if (merged.Count > 0 && span.From <= merged[^1].To)
            {
                merged[^1] = merged[^1] with { To = Max(merged[^1].To, span.To) };
            }
            else
            {
                merged.Add(span);
            }
        }
        var gaps = new List<TimeSpanOf>();
        var cursor = start;
        foreach (var span in merged.Append(new TimeSpanOf(end, end)))
        {
            if (span.From - cursor > Threshold(span.From))
            {
                gaps.AddRange(SplitAtDrawnEdges(new TimeSpanOf(cursor, span.From), drawn).Where(piece => piece.To - piece.From > Threshold(piece.To)));
            }
            cursor = Max(cursor, span.To);
        }
        return gaps;

        TimeSpan Threshold(DateTimeOffset at) => !openEnd || at != end ? IdleGap
            : openWait ? TimeSpan.Zero
            : OpenIdleGap;
    }

    private static IEnumerable<TimeSpanOf> SplitAtDrawnEdges(TimeSpanOf idle, List<TimeSpanOf> drawn)
    {
        var from = idle.From;
        var inside = drawn.Where(d => d.From >= idle.From && d.To <= idle.To);
        foreach (var edge in inside.SelectMany(d => (DateTimeOffset[])[d.From, d.To]).Where(t => t > idle.From && t < idle.To).Distinct().Order().Append(idle.To))
        {
            yield return new TimeSpanOf(from, edge);
            from = edge;
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
