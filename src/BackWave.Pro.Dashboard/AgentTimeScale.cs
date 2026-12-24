namespace BackWave.Pro.Dashboard;

internal readonly record struct TimeSpanOf(DateTimeOffset From, DateTimeOffset To);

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

    private AgentTimeScale(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<TimeBreak> breaks, double perTick)
    {
        Start = start;
        End = end;
        Breaks = breaks;
        _perTick = perTick;
    }

    public DateTimeOffset Start { get; }

    public DateTimeOffset End { get; }

    public IReadOnlyList<TimeBreak> Breaks { get; }

    public bool Dense => Breaks.Count * BreakWidth > MaxBreakShare;

    public static AgentTimeScale Of(DateTimeOffset start, DateTimeOffset end, IEnumerable<TimeSpanOf> busy, bool compress, bool openEnd = false)
    {
        end = end < start ? start : end;
        var total = (end - start).Ticks;
        var (gaps, stretches) = compress ? Cut(start, end, busy, openEnd) : ([], []);
        if (total == 0)
        {
            return new AgentTimeScale(start, end, [], 0);
        }
        if (gaps.Count == 0)
        {
            return new AgentTimeScale(start, end, [], 100d / total);
        }
        var live = total - gaps.Sum(g => (g.To - g.From).Ticks);
        var widths = live == 0 ? [.. gaps.Select(_ => 100d / gaps.Count)] : BreakWidths(gaps, stretches, live);
        var perTick = live == 0 ? 0 : (100 - widths.Sum()) / live;
        var breaks = new List<TimeBreak>(gaps.Count);
        var x = 0d;
        var cursor = start;
        for (var i = 0; i < gaps.Count; i++)
        {
            x += (gaps[i].From - cursor).Ticks * perTick;
            breaks.Add(new TimeBreak(gaps[i].From, gaps[i].To, x, widths[i]) { Open = openEnd && gaps[i].To == end });
            x += widths[i];
            cursor = gaps[i].To;
        }
        return new AgentTimeScale(start, end, breaks, perTick);
    }

    private static double[] BreakWidths(List<TimeSpanOf> gaps, List<long> stretches, long live)
    {
        var ticks = gaps.Select(g => (g.To - g.From).Ticks).ToArray();
        var longest = LongestStretchNoLongerThanEach(ticks, stretches);
        return WidthsAtLeastTheFloor([.. ticks.Select((t, i) => Math.Sqrt(t * longest[i]))], live, Math.Min(BreakWidth, MaxBreakShare / gaps.Count));
    }

    private static double[] LongestStretchNoLongerThanEach(long[] gaps, List<long> stretches)
    {
        stretches.Sort();
        var targets = new double[gaps.Length];
        var longest = 0L;
        foreach (var i in Enumerable.Range(0, gaps.Length).OrderBy(i => gaps[i]))
        {
            longest = Math.Max(longest, LongestUpTo(stretches, gaps[i]));
            targets[i] = longest;
        }
        return targets;
    }

    private static double[] WidthsAtLeastTheFloor(double[] targets, long live, double floor)
    {
        var floored = new bool[targets.Length];
        var (flooredCount, scaled) = (0, targets.Sum());
        while (true)
        {
            var rate = (100 - floor * flooredCount) / (live + scaled);
            var under = Enumerable.Range(0, targets.Length).Where(i => !floored[i] && targets[i] * rate < floor).ToList();
            if (under.Count == 0)
            {
                return [.. targets.Select((t, i) => floored[i] ? floor : t * rate)];
            }
            foreach (var i in under)
            {
                floored[i] = true;
                flooredCount++;
                scaled -= targets[i];
            }
        }
    }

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
            return End == Start ? 0 : 100;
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

    private static (List<TimeSpanOf> Gaps, List<long> Stretches) Cut(DateTimeOffset start, DateTimeOffset end, IEnumerable<TimeSpanOf> busy, bool openEnd)
    {
        var clipped = busy
            .Select(b => new TimeSpanOf(Max(b.From, start), Min(b.To, end)))
            .Where(b => b.From <= b.To)
            .OrderBy(b => b.From)
            .ToList();
        var stretches = clipped.Select(b => (b.To - b.From).Ticks).ToList();
        var merged = new List<TimeSpanOf>();
        foreach (var span in clipped)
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
            var idle = span.From - cursor;
            if (idle > (openEnd && span.From == end ? OpenIdleGap : IdleGap))
            {
                gaps.Add(new TimeSpanOf(cursor, span.From));
            }
            else if (idle > TimeSpan.Zero)
            {
                stretches.Add(idle.Ticks);
            }
            cursor = Max(cursor, span.To);
        }
        return (gaps, stretches);
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
