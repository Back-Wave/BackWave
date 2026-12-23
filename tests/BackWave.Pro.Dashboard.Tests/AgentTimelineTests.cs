using BackWave.Pro.Agents;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;
using Status = BackWave.Pro.Agents.AgentSlotStatus;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentTimelineTests
{
    private static readonly IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>> NoAttempts = new Dictionary<Guid, IReadOnlyList<AttemptRow>>();

    private static TimelineView Build(
        AgentRun run, IReadOnlyList<AgentSlotView> slots, DateTimeOffset now, bool compress = true,
        IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>>? attempts = null, int? limit = null)
        => AgentTimeline.Build(run, slots, AgentSteps.Build(slots, showSystem: false, limit), attempts ?? NoAttempts, null, now, compress, showSystem: false);

    private static TimelineView Build(Scenario scenario, bool compress = true) => Build(scenario.Run, scenario.Slots, scenario.Now, compress);

    private static List<TimelineRow.Line> Lines(TimelineView view) => [.. view.Rows.OfType<TimelineRow.Line>()];

    private static List<TimelineRow.Line> Waits(TimelineView view) => [.. Lines(view).Where(l => l.Kind == LineKind.Wait)];

    private static void AssertInRange(TimelineView view)
    {
        foreach (var mark in Lines(view).Append(view.Root).SelectMany(l => l.Marks))
        {
            Assert.InRange(mark.Left, 0, 100);
            Assert.InRange(mark.Width, 0, 100);
            Assert.InRange(mark.Left + mark.Width, 0, 100.000001);
        }
    }

    [Fact]
    public void Bars_FollowTheAppendOrder_AndFanOutLanesSitIndentedUnderTheirGroup()
    {
        var scenario = Fixtures.Research();
        var view = Build(scenario);

        var selectable = Lines(view).Where(l => l.Select is not null).Select(l => l.Select!.Value).ToList();
        var order = scenario.Slots.Select(s => s.ExecutionId).ToList();
        Assert.Equal(selectable.OrderBy(order.IndexOf), selectable);

        var lines = Lines(view);
        var group = lines.FindIndex(l => l.Kind == LineKind.Group);
        Assert.Equal("3 branches → join Evaluate", lines[group].Sub);
        Assert.Equal(["eu-oj", "news", "arxiv"], lines.Skip(group + 1).Take(3).Select(l => l.Chip));
        Assert.All(lines.Skip(group + 1).Take(3), l => Assert.Equal((1, "Search"), (l.Depth, l.Name)));
        Assert.Equal(0, lines[group + 4].Depth);

        var mainBars = lines.Where(l => l is { Kind: LineKind.Step, Depth: 0 }).Select(l => l.Marks.First(m => m.Kind == MarkKind.Run).Left).ToList();
        Assert.Equal(mainBars.Order(), mainBars);
        AssertInRange(view);
    }

    [Fact]
    public void ADelayLoop_GetsOneMarkedBreakPerWaitOver30Seconds_WithAWaitRowSpanningEachBreak()
    {
        var scenario = Fixtures.DelayLoop(checks: 8);
        var view = Build(scenario);

        var waits = Waits(view);
        Assert.Equal(7, waits.Count);
        Assert.Equal(7, view.Scale.Breaks.Count);
        foreach (var (wait, gap) in waits.Zip(view.Scale.Breaks))
        {
            var bar = Assert.Single(wait.Marks);
            Assert.Equal(MarkKind.Wait, bar.Kind);
            Assert.Equal(gap.X, bar.Left, 6);
            Assert.Equal(gap.X + gap.Width, bar.Left + bar.Width, 6);
            Assert.True(bar.FillsBreak);
        }
        Assert.True(waits[^1].Marks[0].Open);
        Assert.Equal(100, waits[^1].Marks[0].Left + waits[^1].Marks[0].Width, 6);
        AssertInRange(view);

        var linear = Build(scenario, compress: false);
        Assert.Empty(linear.Scale.Breaks);
        Assert.Equal(7, Waits(linear).Count);
        Assert.All(Waits(linear), w => Assert.False(Assert.Single(w.Marks).FillsBreak));
    }

    [Fact]
    public void ADelayOf20Seconds_IsNotCompressed()
    {
        var chain = new SlotChain();
        var until = chain.Clock.AddSeconds(21);
        chain.Node("Check", new Decide.Delay(until, "Check"));
        chain.Pass(new Decide.Release(until, "Check"));
        chain.Pause(until - chain.Clock);
        chain.Node("Check", new Decide.Complete());
        var view = Build(Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);

        Assert.Empty(view.Scale.Breaks);
        Assert.False(Assert.Single(Assert.Single(Waits(view)).Marks).FillsBreak);
    }

    [Fact]
    public void AShortDelayNextToALongHold_IsNotMarkedAsFillingTheHoldsBreak()
    {
        var chain = new SlotChain();
        chain.Node("Check", new Decide.Delay(chain.Clock.AddSeconds(2), "Check"));
        chain.Pass(new Decide.Release(chain.Clock.AddSeconds(1), "Check"));
        chain.Pause(TimeSpan.FromSeconds(1));
        chain.Node("Check", new Decide.Hold(AgentWaitReason.Quarantined, Fixtures.DisableId), seconds: 0.02);
        chain.Pause(TimeSpan.FromMinutes(3));
        chain.Node("Check", new Decide.Complete());
        var view = Build(Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);

        var waits = Waits(view).Select(w => (w.Name, Assert.Single(w.Marks).FillsBreak)).ToList();
        Assert.Single(view.Scale.Breaks);
        Assert.Contains(waits, w => w.Name.StartsWith("delayed", StringComparison.Ordinal) && !w.FillsBreak);
        Assert.Contains(waits, w => w.Name.StartsWith("held", StringComparison.Ordinal) && w.FillsBreak);
    }

    [Fact]
    public void SignalApprovalHoldAndChildWaits_EachDrawAWaitMark()
    {
        foreach (var (scenario, label) in (IEnumerable<(Scenario, string)>)
            [
                (Fixtures.Quarantined(), "for signal approve-scope"),
                (Fixtures.Refund(), "for approval"),
                (Fixtures.Paused(), "paused"),
                (Fixtures.Child(), "child run"),
            ])
        {
            var view = Build(scenario);
            var line = Lines(view).First(l => l.Name.Contains(label, StringComparison.Ordinal));
            Assert.Contains(line.Marks, m => m.Kind == MarkKind.Wait);
            AssertInRange(view);
        }
    }

    [Fact]
    public void AFanOutLaneHeldFor10Minutes_GetsAnIndentedWaitRow_AndACompressedBreak()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("web", "Search"), ("docs", "Search"));
        var forked = chain.Clock;
        chain.Node("Search", new Decide.Complete(), seconds: 2, branch: "docs");
        var held = chain.Node("Search", new Decide.Hold(AgentWaitReason.Paused, Fixtures.DisableId), seconds: 0.02, branch: "web");
        chain.Pause(TimeSpan.FromMinutes(10));
        var resumed = chain.Node("Search", new Decide.Complete(), seconds: 2, branch: "web");
        var join = chain.Node("Merge", new Decide.Complete());
        var slots = chain.Slots.Select(s => s.ExecutionId == join.ExecutionId ? s with { QueuedAt = forked } : s).ToList();

        var view = Build(Fixtures.Run(chain, AgentRunStatus.Completed), slots, chain.Clock);

        var lines = Lines(view);
        var wait = Assert.Single(Waits(view));
        Assert.Equal(1, wait.Depth);
        Assert.StartsWith("paused 10m", wait.Name, StringComparison.Ordinal);
        Assert.Equal((resumed.ExecutionId, 1), (lines[lines.IndexOf(wait) + 1].Select, lines[lines.IndexOf(wait) + 1].Depth));
        var gap = Assert.Single(view.Scale.Breaks);
        Assert.InRange(held.EndedAt!.Value, gap.From, gap.To);
        Assert.Equal(resumed.StartedAt, gap.To);
        var bar = Assert.Single(wait.Marks);
        Assert.InRange(bar.Left, gap.X, gap.X + gap.Width);
        Assert.Equal(gap.X + gap.Width, bar.Left + bar.Width, 6);
        Assert.True(Lines(view).Single(l => l.Name == "Merge").Marks.Single(m => m.Kind == MarkKind.Run).Left > gap.X + gap.Width);
        AssertInRange(view);
    }

    [Fact]
    public void AChildRunRow_SelectsItsSlot_AndLinksTheChild()
    {
        var scenario = Fixtures.Child();
        var child = Lines(Build(scenario)).Where(l => l.Kind == LineKind.Child).ToList();

        Assert.Equal([Fixtures.KycChild, Fixtures.ProvisionChild], child.Select(l => l.ChildRun!.Value));
        Assert.All(child, l => Assert.NotNull(l.Select));
        Assert.True(child[^1].Marks[0].Open);
    }

    [Fact]
    public void AnOpenRun_DrawsItsRunningBarAndItsWait_ToNow()
    {
        var refund = Build(Fixtures.Refund());
        var wait = Assert.Single(Waits(refund)).Marks[0];
        Assert.True(wait.Open);
        Assert.Equal(100, wait.Left + wait.Width, 6);

        var chain = new SlotChain();
        chain.Node("Fetch", new Decide.Continue("Match"));
        chain.Node("Match", null, Status.Running);
        var now = chain.Clock.AddSeconds(5);
        var view = Build(Fixtures.Run(chain, AgentRunStatus.Running), chain.Slots, now);
        var running = Lines(view).Single(l => l.Name == "Match").Marks.Single(m => m.Kind == MarkKind.Run);
        Assert.True(running.Open);
        Assert.Equal(100, running.Left + running.Width, 6);
        Assert.Equal(now, view.Scale.End);
        Assert.Equal("6 s…", view.Root.Took);
        Assert.Equal("5 s…", Lines(view).Single(l => l.Name == "Match").Took);

        var queued = new SlotChain();
        queued.Node("Fetch", new Decide.Continue("Match"));
        queued.Node("Match", null, Status.Queued);
        var waiting = Build(Fixtures.Run(queued, AgentRunStatus.Running), queued.Slots, queued.Clock.AddSeconds(67));
        Assert.Equal("1m…", Lines(waiting).Single(l => l.Name == "Match").Took);
    }

    [Theory]
    [InlineData(5, Status.Queued, "5 s…")]
    [InlineData(55, Status.Queued, "55 s…")]
    [InlineData(67, Status.Queued, "1m…")]
    [InlineData(24, Status.Running, "24 s…")]
    [InlineData(185, Status.Running, "3m…")]
    public void AnOpenStep_ReadsTheSameTook_InItsTimelineRow_AsInTheInspectorAndTheStepsList(double seconds, Status status, string took)
    {
        var chain = new SlotChain();
        chain.Node("Fetch", new Decide.Continue("Match"));
        var open = chain.Node("Match", null, status);
        var now = (open.StartedAt ?? open.QueuedAt!.Value).AddSeconds(seconds);

        var run = Fixtures.Run(chain, AgentRunStatus.Running);
        var row = Lines(Build(run, chain.Slots, now)).Single(l => l.Name == "Match");

        Assert.Equal((took, took), (row.Took, AgentSlotText.Took(open, run, now)));
    }

    [Fact]
    public void ASlotWithMoreThanOneAttempt_DrawsABarPerAttempt()
    {
        var chain = new SlotChain();
        var flaky = chain.Node("Match", new Decide.Complete(), attempts: 2, seconds: 10);
        var started = flaky.StartedAt!.Value;
        var attempts = new Dictionary<Guid, IReadOnlyList<AttemptRow>>
        {
            [flaky.ExecutionId] =
            [
                new AttemptRow(1, AttemptOutcome.Failed, started, started.AddSeconds(2), "boom"),
                new AttemptRow(2, AttemptOutcome.Succeeded, started.AddSeconds(6), flaky.EndedAt, null),
            ],
        };
        var view = Build(Fixtures.Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock, attempts: attempts);

        var line = Lines(view).Single();
        var bars = line.Marks.Where(m => m.Kind == MarkKind.Run).ToList();
        Assert.Equal(["red", "green"], bars.Select(b => b.Tone));
        Assert.True(bars[0].Left + bars[0].Width < bars[1].Left);
        Assert.Equal("2 attempts", line.Sub);
        Assert.StartsWith("Match · Complete · ", line.Title, StringComparison.Ordinal);
        Assert.EndsWith(" · 2 attempts", line.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void SlotsWithNoStartTime_DrawATickWhereTheyEnded_OrSayNoTiming()
    {
        var scenario = Fixtures.Research();
        var slots = scenario.Slots.Select((s, i) => i == 0 ? s with { QueuedAt = null, StartedAt = null, EndedAt = null } : s with { QueuedAt = null, StartedAt = null })
            .ToList();
        var view = Build(scenario.Run, slots, scenario.Now);

        var lines = Lines(view);
        var first = lines.First(l => l.Select == slots[0].ExecutionId);
        Assert.True(first.NoTiming);
        Assert.Empty(first.Marks);
        Assert.EndsWith(" · no timing", first.Title, StringComparison.Ordinal);
        var ticked = lines.Where(l => l is { Kind: LineKind.Step } && !l.NoTiming).ToList();
        Assert.NotEmpty(ticked);
        Assert.All(ticked, l => Assert.Equal(MarkKind.Tick, Assert.Single(l.Marks).Kind));
        Assert.All(ticked, l => Assert.Contains(" · start time unknown · ended ", l.Title, StringComparison.Ordinal));
        AssertInRange(view);
    }

    [Fact]
    public void RolledOverSegments_GetADividerAtEachBoundary()
    {
        var first = new SlotChain(Fixtures.T0, Guid.NewGuid());
        first.Node("Tick", new Decide.Continue("Tick"));
        var second = new SlotChain(first.Clock, Guid.NewGuid());
        first.Pass(new Decide.RollOver(second.Segment));
        second.Node("Tick", new Decide.Continue("Tick"));
        second.Node("Tick", new Decide.Complete());
        var run = Fixtures.Run(first, AgentRunStatus.Completed) with { Segments = [first.Segment, second.Segment] };

        var view = Build(run, [.. first.Slots, .. second.Slots], second.Clock);

        Assert.Equal([1, 2], view.Rows.OfType<TimelineRow.Segment>().Select(s => s.Number));
        Assert.IsType<TimelineRow.Segment>(view.Rows[0]);
        Assert.Null(view.Purged);
    }

    [Fact]
    public void APurgedFirstSegment_MovesTheWindowStartToTheEarliestShownTime_AndSaysSo()
    {
        var kept = new SlotChain(Fixtures.T0.AddHours(3), Guid.NewGuid());
        kept.Node("Tick", new Decide.Continue("Tick"));
        kept.Node("Tick", new Decide.Complete());
        var purged = Guid.NewGuid();
        var run = Fixtures.Run(kept, AgentRunStatus.Completed) with { RunId = purged, Segments = [purged, kept.Segment] };

        var view = Build(run, kept.Slots, kept.Clock);

        Assert.Equal(kept.Slots[0].QueuedAt, view.Scale.Start);
        Assert.Equal("segment 1 purged by retention · their steps are not shown", view.Purged);
        Assert.Equal(2, Assert.IsType<TimelineRow.Segment>(view.Rows[0]).Number);
    }

    [Fact]
    public void TheEarlierSlotsWindow_StartsTheScaleAtTheFirstShownSlot()
    {
        var scenario = Fixtures.DelayLoop(checks: 8);
        var view = Build(scenario.Run, scenario.Slots, scenario.Now, limit: 4);

        Assert.IsType<TimelineRow.Earlier>(view.Rows[0]);
        Assert.True(view.Scale.Start > scenario.Run.StartedAt);
        AssertInRange(view);
    }

    [Fact]
    public void TheTimelineSaysStartTimesAreUnknown_WhenHistoryIsOff_OrTheStoreCannotReadItInBatches()
    {
        Assert.Null(AgentTimeline.HistoryNote(recordingDisabled: false, storeReadsHistory: true));
        Assert.StartsWith("Start times are unknown: this host records no job history", AgentTimeline.HistoryNote(true, true), StringComparison.Ordinal);
        Assert.StartsWith("Start times are unknown: this host records no job history", AgentTimeline.HistoryNote(true, false), StringComparison.Ordinal);
        Assert.StartsWith(
            "Start times are unknown: this host's job store does not read job history in batches", AgentTimeline.HistoryNote(false, false),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheAxisLabelsEachBreak_AndLabelsBreaksTooCloseToLabelApartOnce_OverTheirCluster()
    {
        var at = Fixtures.T0;
        TimeBreak Gap(double x, int seconds = 40) => new(at, at.AddSeconds(seconds), x, 2);

        var labels = AgentTimeline.BreakLabelsOf([Gap(0), Gap(5), Gap(14, 41), Gap(40), Gap(70), Gap(92)]);

        Assert.Equal(
            [(0d, 16d, "3 gaps"), (40, 42, "40 s"), (70, 72, "40 s"), (92, 94, "40 s")],
            labels.Select(l => (l.From, l.To, l.Text)));
        Assert.Equal("3 idle gaps, compressed: 40 s, 40 s, 41 s", labels[0].Title);
        Assert.Equal("40 s idle, compressed", labels[1].Title);

        var pair = Assert.Single(AgentTimeline.BreakLabelsOf([Gap(80), Gap(84)]));
        Assert.Equal((80d, 86d, "2 × 40 s"), (pair.From, pair.To, pair.Text));
    }
}
