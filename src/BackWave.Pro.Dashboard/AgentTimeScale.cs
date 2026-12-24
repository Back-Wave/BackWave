namespace BackWave.Pro.Dashboard;

internal readonly record struct TimeSpanOf(DateTimeOffset From, DateTimeOffset To)
{
    public long Ticks => (To - From).Ticks;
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
        bool openWait = false)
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
            : Targets(gaps, InLiveTime(drawnSpans, gaps), live, open);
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

    private static (double[] Targets, double Reserve) Targets(List<TimeSpanOf> gaps, List<long> stretches, long live, bool open)
    {
        var shorter = gaps.Select(g => (double)LongestUpTo(stretches, g.Ticks)).ToArray();
        var ideals = gaps.Select((g, i) => Math.Sqrt(g.Ticks * (shorter[i] > 0 ? shorter[i] : g.Ticks))).ToArray();
        var floors = gaps.Select((g, i) => shorter[i] > 0 || stretches.Count == 0 ? shorter[i] : g.Ticks).ToArray();
        var longest = stretches.Count > 0 ? stretches[^1] : 0d;
        var closed = open ? gaps.Count - 1 : gaps.Count;
        var budget = live * MaxBreakShare / (100 - MaxBreakShare);
        var level = Level(Total, budget, ideals.Take(closed).Append(budget).Append(longest).Max());
        double[] targets = [.. gaps.Select((_, i) => Math.Min(ideals[i], Math.Max(floors[i], level)))];
        return (targets, open ? Math.Max(longest, level) : 0);

        double Total(double at) => Enumerable.Range(0, closed).Sum(i => Math.Min(ideals[i], Math.Max(floors[i], at))) + (open ? Math.Max(longest, at) : 0);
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
