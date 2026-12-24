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
    public void OneGapOver30Seconds_TakesAtMostTheCap_AndTheRestStaysLinear()
    {
        var scale = AgentTimeScale.Of(At(0), At(65), [Busy(0, 10), Busy(55, 65)], compress: true);

        var gap = Assert.Single(scale.Breaks);
        Assert.Equal((At(10), At(55)), (gap.From, gap.To));
        var perSecond = (100 - AgentTimeScale.MaxBreakShare) / 20;
        Assert.Equal(AgentTimeScale.MaxBreakShare, gap.Width, 6);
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

    [Theory]
    [InlineData(1.5, 37.5)]
    [InlineData(2.5, 50)]
    [InlineData(12, 50)]
    [InlineData(31, 50)]
    [InlineData(86_400, 50)]
    public void TheIdleTailOfARunThatStillWaits_IsOneOpenBreak_FromItsFirstSecond_InRoomSetAsideForItsCap(double waited, double width)
    {
        var scale = AgentTimeScale.Of(At(0), At(2 + waited), [Busy(0, 2)], compress: true, openEnd: true);

        var tail = Assert.Single(scale.Breaks);
        Assert.Equal((At(2), At(2 + waited), true), (tail.From, tail.To, tail.Open));
        Assert.Equal(50, tail.X, 6);
        Assert.Equal(width, tail.Width, 6);
        Assert.Equal(50 + width, scale.EndX, 6);
        Assert.Equal(scale.EndX, scale.X(At(2 + waited)), 6);
    }

    [Fact]
    public void AnEndedRunsIdleTail_AndAnIdleGapBeforeTheEnd_StillNeedMoreThan30Seconds()
    {
        var ended = AgentTimeScale.Of(At(0), At(14), [Busy(0, 2)], compress: true);
        var inside = AgentTimeScale.Of(At(0), At(20), [Busy(0, 2), Busy(14, 20)], compress: true, openEnd: true);
        var fresh = AgentTimeScale.Of(At(0), At(2.8), [Busy(0, 2)], compress: true, openEnd: true);

        Assert.Equal((0, 0, 0), (ended.Breaks.Count, inside.Breaks.Count, fresh.Breaks.Count));
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void MoreBreaksThanFitAtTheFixedWidth_AreDense(int gaps, bool dense)
    {
        var busy = Enumerable.Range(0, gaps + 1).Select(i => Busy(i * 60, i * 60 + 1)).ToList();

        var scale = AgentTimeScale.Of(At(0), At(gaps * 60 + 1), busy, compress: true);

        Assert.Equal((gaps, dense), (scale.Breaks.Count, scale.Dense));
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
    public void ManyGapsThatTheCapCannotHold_EachDrawAsWideAsTheLongestStepNoLongerThanThem_AndAreDense()
    {
        var busy = Enumerable.Range(0, 41).Select(i => Busy(i * 3600, i * 3600 + 1)).ToList();
        var scale = AgentTimeScale.Of(At(0), At(40 * 3600 + 1), busy, compress: true);

        Assert.Equal(40, scale.Breaks.Count);
        Assert.True(scale.Dense);
        var perSecond = 100d / (41 + 40);
        Assert.All(scale.Breaks, b => Assert.Equal(perSecond, b.Width, 6));
        Assert.All(busy, b => Assert.Equal(perSecond, scale.Width(b.From, b.To), 6));
    }

    [Fact]
    public void ManyGapsBehindALongStep_EachDrawAtLeastAsWideAsThatStep_AndTheStepsTakeTheRest()
    {
        var busy = Enumerable.Range(0, 41).Select(i => Busy(i * 3600, i * 3600 + (i == 0 ? 60 : 1))).ToList();
        var scale = AgentTimeScale.Of(At(0), At(40 * 3600 + 1), busy, compress: true);

        var step = scale.Width(At(0), At(60));
        Assert.All(scale.Breaks, b => Assert.True(b.Width >= step - 1e-9, $"{b.Width}"));
        Assert.Equal(100, scale.Breaks.Sum(b => b.Width) + busy.Sum(b => scale.Width(b.From, b.To)), 6);
    }

    [Fact]
    public void AShortFirstStepBeforeLongWaits_IsDrawnNoWiderThanAnyWait()
    {
        var busy = new[] { Busy(0, 0.154), Busy(40.154, 40.158), Busy(110.158, 110.162) };
        var scale = AgentTimeScale.Of(At(0), At(121), busy, compress: true, openEnd: true);

        Assert.Equal(3, scale.Breaks.Count);
        var check = scale.Width(At(0), At(0.154));
        Assert.All(scale.Breaks, b => Assert.True(check <= b.Width + 1e-9, $"a 154 ms step is {check:0.##}% wide, a {(b.To - b.From).TotalSeconds:0} s wait {b.Width:0.##}%"));
    }

    [Fact]
    public void AnHourLongWait_IsDrawnNoNarrowerThanAShorterWait_ButFarNarrowerThanItsTrueLength()
    {
        var busy = new[] { Busy(0, 20), Busy(60, 60.1), Busy(3660.1, 3660.2) };
        var scale = AgentTimeScale.Of(At(0), At(3660.2), busy, compress: true);

        var step = scale.Width(At(0), At(20));
        Assert.True(step <= scale.Breaks[0].Width + 1e-9 && scale.Breaks[0].Width <= scale.Breaks[1].Width + 1e-9);
        Assert.Equal(step, scale.Breaks[1].Width, 6);

        var steps = Enumerable.Range(0, 20).Select(i => Busy(2 * i, 2 * i + 2)).Append(Busy(71, 73)).Append(Busy(3673, 3675)).ToList();
        var roomy = AgentTimeScale.Of(At(0), At(3675), steps, compress: true);
        var (wait, hour) = (roomy.Breaks[0].Width, roomy.Breaks[1].Width);
        Assert.True(roomy.Width(At(0), At(2)) <= wait && wait < hour, $"{wait} {hour}");
        Assert.Equal(AgentTimeScale.MaxBreakShare, wait + hour, 6);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void NoStretchOfLiveTime_IsDrawnWiderThanABreakForALongerGap(int seed)
    {
        var random = new Random(seed);
        for (var layout = 0; layout < 200; layout++)
        {
            var busy = new List<TimeSpanOf>();
            var at = 0d;
            for (var step = random.Next(1, 12); step > 0; step--)
            {
                var length = Math.Pow(10, random.NextDouble() * 5 - 3);
                busy.Add(Busy(at, at + length));
                at += length + (random.Next(3) == 0 ? random.NextDouble() * 7200 : random.NextDouble() * 5);
            }
            var scale = AgentTimeScale.Of(At(0), At(at), busy, compress: true, openEnd: random.Next(2) == 0);

            foreach (var span in busy)
            {
                var drawn = scale.Width(span.From, span.To);
                foreach (var gap in scale.Breaks.Where(b => b.To - b.From >= span.To - span.From))
                {
                    Assert.True(drawn <= gap.Width + 1e-6, $"layout {layout}: a {(span.To - span.From).TotalSeconds:0.###} s step is {drawn:0.###}% wide, a {(gap.To - gap.From).TotalSeconds:0.#} s gap {gap.Width:0.###}%");
                }
            }
            foreach (var (shorter, longer) in scale.Breaks.SelectMany(a => scale.Breaks.Where(b => b.To - b.From > a.To - a.From).Select(b => (a, b))))
            {
                Assert.True(shorter.Width <= longer.Width + 1e-6, $"layout {layout}: a longer gap is drawn narrower than a shorter one");
            }
            Assert.Equal(scale.Breaks is [.., { Open: true }] ? scale.EndX : 100, scale.X(At(at)), 6);
        }
    }

    [Theory]
    [InlineData(0.001)]
    [InlineData(0.5)]
    public void AnOpenWait_KeepsItsRoomFromItsFirstInstant_SoTheStepsDoNotMoveWhenItPassesASecond(double waited)
    {
        var busy = new[] { Busy(0, 3), Busy(100, 130) };
        AgentTimeScale ScaleAt(double now) => AgentTimeScale.Of(At(0), At(now), busy, compress: true, openEnd: true, drawn: [.. busy, Busy(130, now)], openWait: true);

        var (early, late) = (ScaleAt(130 + waited), ScaleAt(131.5));

        Assert.Equal(late.X(At(100)), early.X(At(100)), 9);
        Assert.Equal(late.Width(At(100), At(130)), early.Width(At(100), At(130)), 9);
        Assert.True(early.Breaks[^1].Open);
    }

    [Fact]
    public void AClosedWaitThatEndsAtTheLatestStamp_OfARunThatRuns_IsNoOpenBreak()
    {
        var busy = new[] { Busy(0, 3), Busy(3.5, 3.5) };

        var scale = AgentTimeScale.Of(At(0), At(3.5), busy, compress: true, openEnd: true, drawn: [.. busy, Busy(3, 3.5)]);

        Assert.Empty(scale.Breaks);
        Assert.Equal(100, scale.EndX);
    }

    [Fact]
    public void AWaitThatSpansAnotherLanesWork_DoesNotSplitTheIdleGapItEndsIn()
    {
        var busy = new[] { Busy(0, 1), Busy(100, 101), Busy(200, 201) };
        var held = Busy(1, 150);

        var scale = AgentTimeScale.Of(At(0), At(201), busy, compress: true, drawn: [.. busy, held]);

        Assert.Equal(new[] { (At(1), At(100)), (At(101), At(200)) }, scale.Breaks.Select(b => (b.From, b.To)).ToArray());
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
