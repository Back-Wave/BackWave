namespace BackWave.Pro.Dashboard;

internal readonly record struct TimeSpanOf(DateTimeOffset From, DateTimeOffset To);

internal sealed record TimeBreak(DateTimeOffset From, DateTimeOffset To, double X, double Width);

// Maps a time to a horizontal position, in percent of the track, over a window. Each idle gap longer than IdleGap
// shrinks to a fixed-width break, so a run that waited an hour between two one-second steps still shows its steps.
internal sealed class AgentTimeScale
{
    public static readonly TimeSpan IdleGap = TimeSpan.FromSeconds(30);

    public const double BreakWidth = 2.5;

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

    public static AgentTimeScale Of(DateTimeOffset start, DateTimeOffset end, IEnumerable<TimeSpanOf> busy, bool compress)
    {
        end = end < start ? start : end;
        var total = (end - start).Ticks;
        var gaps = compress ? Gaps(start, end, busy) : [];
        if (total == 0)
        {
            return new AgentTimeScale(start, end, [], 0);
        }
        if (gaps.Count == 0)
        {
            return new AgentTimeScale(start, end, [], 100d / total);
        }
        var live = total - gaps.Sum(g => (g.To - g.From).Ticks);
        var width = live == 0 ? 100d / gaps.Count : Math.Min(BreakWidth, MaxBreakShare / gaps.Count);
        var perTick = live == 0 ? 0 : (100 - width * gaps.Count) / live;
        var breaks = new List<TimeBreak>(gaps.Count);
        var x = 0d;
        var cursor = start;
        foreach (var gap in gaps)
        {
            x += (gap.From - cursor).Ticks * perTick;
            breaks.Add(new TimeBreak(gap.From, gap.To, x, width));
            x += width;
            cursor = gap.To;
        }
        return new AgentTimeScale(start, end, breaks, perTick);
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

    private static List<TimeSpanOf> Gaps(DateTimeOffset start, DateTimeOffset end, IEnumerable<TimeSpanOf> busy)
    {
        var merged = new List<TimeSpanOf>();
        foreach (var span in busy
            .Select(b => new TimeSpanOf(Max(b.From, start), Min(b.To, end)))
            .Where(b => b.From <= b.To)
            .OrderBy(b => b.From))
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
            if (span.From - cursor > IdleGap)
            {
                gaps.Add(new TimeSpanOf(cursor, span.From));
            }
            cursor = Max(cursor, span.To);
        }
        return gaps;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
