namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentTimeScaleTests
{
    private static readonly DateTimeOffset T0 = Fixtures.T0;

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static TimeSpanOf Busy(double from, double to) => new(At(from), At(to));

    [Fact]
    public void WithNoIdleGap_TheScaleIsLinear()
    {
        var scale = AgentTimeScale.Of(At(0), At(100), [Busy(0, 60), Busy(50, 100)], compress: true);

        Assert.Empty(scale.Breaks);
        Assert.Equal(0, scale.X(At(0)));
        Assert.Equal(25, scale.X(At(25)), 6);
        Assert.Equal(100, scale.X(At(100)));
    }

    [Fact]
    public void OneGapOver30Seconds_BecomesOneBreakOfTheFixedWidth_AndTheRestStaysLinear()
    {
        var scale = AgentTimeScale.Of(At(0), At(65), [Busy(0, 10), Busy(55, 65)], compress: true);

        var gap = Assert.Single(scale.Breaks);
        Assert.Equal((At(10), At(55)), (gap.From, gap.To));
        Assert.Equal(AgentTimeScale.BreakWidth, gap.Width, 6);
        var perSecond = (100 - AgentTimeScale.BreakWidth) / 20;
        Assert.Equal(10 * perSecond, gap.X, 6);
        Assert.Equal(5 * perSecond, scale.X(At(5)), 6);
        Assert.Equal(gap.X + gap.Width, scale.X(At(55)), 6);
        Assert.Equal(gap.X + gap.Width + 5 * perSecond, scale.X(At(60)), 6);
        Assert.Equal(gap.X + gap.Width / 2, scale.X(At(32.5)), 6);
    }

    [Fact]
    public void AGapOfExactly30Seconds_IsNotCompressed()
    {
        var scale = AgentTimeScale.Of(At(0), At(40), [Busy(0, 5), Busy(35, 40)], compress: true);

        Assert.Empty(scale.Breaks);
        Assert.Equal(50, scale.X(At(20)), 6);
    }

    [Fact]
    public void GapsAtTheWindowsStartAndEnd_AreCompressed()
    {
        var scale = AgentTimeScale.Of(At(0), At(200), [Busy(60, 70)], compress: true);

        Assert.Equal(new[] { (At(0), At(60)), (At(70), At(200)) }, scale.Breaks.Select(b => (b.From, b.To)).ToArray());
        Assert.Equal(0, scale.Breaks[0].X);
        Assert.Equal(100, scale.Breaks[1].X + scale.Breaks[1].Width, 6);
        Assert.Equal(scale.Breaks[0].Width, scale.X(At(60)), 6);
        Assert.Equal(100 - scale.Breaks[1].Width, scale.X(At(70)), 6);
    }

    [Fact]
    public void OverlappingAndTouchingBusyIntervals_Merge()
    {
        var scale = AgentTimeScale.Of(At(0), At(100), [Busy(0, 20), Busy(10, 30), Busy(30, 40), Busy(80, 100)], compress: true);

        var gap = Assert.Single(scale.Breaks);
        Assert.Equal((At(40), At(80)), (gap.From, gap.To));
    }

    [Fact]
    public void BusyIntervalsOutsideTheWindow_AreClipped()
    {
        var scale = AgentTimeScale.Of(At(100), At(200), [Busy(0, 110), Busy(190, 400), Busy(500, 600)], compress: true);

        var gap = Assert.Single(scale.Breaks);
        Assert.Equal((At(110), At(190)), (gap.From, gap.To));
        Assert.Equal(0, scale.X(At(0)));
        Assert.Equal(100, scale.X(At(600)));
    }

    [Fact]
    public void AZeroLengthWindow_AndInstantIntervals_StayInRange()
    {
        var empty = AgentTimeScale.Of(At(5), At(5), [Busy(5, 5)], compress: true);
        Assert.Empty(empty.Breaks);
        Assert.All((double[])[empty.X(At(0)), empty.X(At(5)), empty.X(At(9))], x => Assert.InRange(x, 0, 100));

        var instants = AgentTimeScale.Of(At(0), At(300), [Busy(0, 0), Busy(100, 100), Busy(300, 300)], compress: true);
        Assert.Equal(2, instants.Breaks.Count);
        Assert.Equal(100, instants.Breaks.Sum(b => b.Width), 6);
        foreach (var second in Enumerable.Range(0, 301))
        {
            Assert.InRange(instants.X(At(second)), 0, 100);
        }

        var idle = AgentTimeScale.Of(At(0), At(300), [], compress: true);
        Assert.Equal(100, Assert.Single(idle.Breaks).Width);
        Assert.Equal(50, idle.X(At(150)), 6);
    }

    [Fact]
    public void ManyGaps_NeverTakeMoreThanTheCappedShareOfTheWidth()
    {
        var busy = Enumerable.Range(0, 41).Select(i => Busy(i * 3600, i * 3600 + 1)).ToList();
        var scale = AgentTimeScale.Of(At(0), At(40 * 3600 + 1), busy, compress: true);

        Assert.Equal(40, scale.Breaks.Count);
        Assert.Equal(AgentTimeScale.MaxBreakShare, scale.Breaks.Sum(b => b.Width), 6);
        Assert.All(scale.Breaks, b => Assert.Equal(AgentTimeScale.MaxBreakShare / 40, b.Width, 6));
        Assert.Equal(100 - AgentTimeScale.MaxBreakShare, busy.Sum(b => scale.Width(b.From, b.To)), 6);
    }

    [Fact]
    public void CompressionOff_IsLinear_WithNoBreaks()
    {
        var scale = AgentTimeScale.Of(At(0), At(100), [Busy(0, 10), Busy(90, 100)], compress: false);

        Assert.Empty(scale.Breaks);
        Assert.Equal(50, scale.X(At(50)), 6);
    }

    [Fact]
    public void X_IsMonotonic_AndRunsFrom0AtTheStartTo100AtTheEnd()
    {
        var busy = new[] { Busy(0, 3), Busy(40, 41), Busy(41.5, 44), Busy(400, 420), Busy(3000, 3010) };
        var scale = AgentTimeScale.Of(At(0), At(3600), busy, compress: true);

        Assert.Equal(0, scale.X(At(0)));
        Assert.Equal(100, scale.X(At(3600)));
        var last = -1d;
        for (var tenth = 0; tenth <= 36_000; tenth++)
        {
            var x = scale.X(At(tenth / 10d));
            Assert.True(x >= last, $"X fell from {last} to {x} at {tenth / 10d} s");
            last = x;
        }
    }
}
