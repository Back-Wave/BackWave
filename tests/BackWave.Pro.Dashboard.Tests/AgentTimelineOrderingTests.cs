using BackWave.Pro.Agents;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;
using Status = BackWave.Pro.Agents.AgentSlotStatus;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentTimelineOrderingTests
{
    private const double Tolerance = 1e-9;

    private static readonly IReadOnlyDictionary<Guid, IReadOnlyList<AttemptRow>> NoAttempts = new Dictionary<Guid, IReadOnlyList<AttemptRow>>();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void InAnySequentialTimeline_ALongerSpanIsNeverDrawnNarrower_WaitsKeepToTheirCap_AndEveryMarkHasWidth(int seed)
    {
        var random = new Random(seed);
        for (var layout = 0; layout < 250; layout++)
        {
            var timeline = Timeline.Generate(random);
            var view = timeline.Build(timeline.Now);
            var spans = timeline.DrawnSpans(view);

            foreach (var (span, drawn) in spans)
            {
                Assert.True(drawn > 0, $"layout {layout} (seed {seed}): a {Seconds(span)} {span.Kind} is drawn {drawn}% wide\n{timeline}");
            }
            foreach (var (longer, wide) in spans)
            {
                foreach (var (shorter, narrow) in spans.Where(s => s.Span.Length < longer.Length))
                {
                    Assert.True(
                        wide >= narrow - Tolerance,
                        $"layout {layout} (seed {seed}): a {Seconds(longer)} {longer.Kind} is {wide:0.####}% wide, a {Seconds(shorter)} {shorter.Kind} {narrow:0.####}%\n{timeline}");
                }
            }

            var share = view.Scale.Breaks.Sum(b => b.Width);
            var floor = timeline.ShareTheOrderingNeeds();
            Assert.True(
                share <= Math.Max(AgentTimeScale.MaxBreakShare, floor) + 1e-6,
                $"layout {layout} (seed {seed}): waits take {share:0.#########}% of the track, the cap is {AgentTimeScale.MaxBreakShare}% and the ordering needs {floor:0.#########}%\n{timeline}");
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    public void ALiveRefreshOfAWaitingRun_MovesOnlyTheWaitThatGrows(int seed)
    {
        var random = new Random(seed);
        for (var layout = 0; layout < 100; layout++)
        {
            var timeline = Timeline.Generate(random, waiting: true);
            var first = timeline.Build(timeline.Now);
            foreach (var later in (double[])[1, 5, 30, 600, 3600, 86_400 * 7])
            {
                var next = timeline.Build(timeline.Now.AddSeconds(later));
                Assert.Equal(Fixed(first), Fixed(next));
                Assert.Equal(first.Scale.Breaks.SkipLast(1).Select(b => (b.X, b.Width)), next.Scale.Breaks.SkipLast(1).Select(b => (b.X, b.Width)));
                Assert.Equal(first.Scale.Breaks[^1].X, next.Scale.Breaks[^1].X, 9);
                Assert.Equal(first.BreakLabels.Select(l => (Math.Round(l.From, 9), Math.Round(l.To, 9))), next.BreakLabels.Select(l => (Math.Round(l.From, 9), Math.Round(l.To, 9))));
                Assert.True(next.Scale.Breaks[^1].Width >= first.Scale.Breaks[^1].Width - Tolerance);
            }
        }

        static List<(double, double)> Fixed(TimelineView view)
            => [.. view.Rows.OfType<TimelineRow.Line>().SelectMany(l => l.Marks).Where(m => !m.Open).Select(m => (Math.Round(m.Left, 9), Math.Round(m.Width, 9)))];
    }

    [Fact]
    public void AStepThatQueuedLong_IsDrawnNoWiderThanALongerWaitAfterIt()
    {
        var timeline = new Timeline();
        timeline.Step(queued: 0, ran: 1, Timeline.Then.Continue);
        timeline.Step(queued: 50, ran: 20, Timeline.Then.Delay, waited: 40);
        timeline.Step(queued: 0, ran: 1, Timeline.Then.Complete);
        var view = timeline.Build(timeline.Now);

        var run = timeline.DrawnSpans(view).Single(s => s.Span is { Kind: MarkKind.Run, Length: 20 }).Drawn;
        var wait = timeline.DrawnSpans(view).Single(s => s.Span.Kind == MarkKind.Wait).Drawn;
        Assert.True(run <= wait + Tolerance, $"a 20 s run is {run:0.##}% wide, the 40 s wait after it {wait:0.##}%");
    }

    [Theory]
    [InlineData(3600)]
    [InlineData(86_400)]
    public void ALongWaitAmongShortSteps_TakesNoMoreThanTheCap(double waited)
    {
        var timeline = new Timeline();
        for (var i = 0; i < 5; i++)
        {
            timeline.Step(queued: 0, ran: 2, Timeline.Then.Continue);
        }
        timeline.Step(queued: 0, ran: 2, Timeline.Then.Delay, waited: waited);
        for (var i = 0; i < 4; i++)
        {
            timeline.Step(queued: 0, ran: 2, Timeline.Then.Continue);
        }
        timeline.Step(queued: 0, ran: 2, Timeline.Then.Complete);
        var view = timeline.Build(timeline.Now);

        var gap = Assert.Single(view.Scale.Breaks);
        Assert.InRange(gap.Width, 0, AgentTimeScale.MaxBreakShare + 1e-9);
    }

    [Fact]
    public void EveryQueueRunAndWaitMark_IsDrawnAtLeastTheOneMinimumWidth_SoTheFloorKeepsTheirOrder()
    {
        var assembly = typeof(BackWave.Dashboard.BackWaveDashboardOptions).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith("agent-runs.css", StringComparison.Ordinal)))!;
        var css = new StreamReader(stream).ReadToEnd();

        Assert.Matches(@"(?m)^\.ag-tl \{[^}]*--tl-min: \d+px;", css);
        Assert.Contains("min-width: var(--tl-min);", Rule(css, "ag-tl-q"));
        Assert.Contains("min-width: var(--tl-min);", Rule(css, "ag-tl-bar"));
        Assert.Contains("width: max(var(--w), var(--tl-min));", Rule(css, "ag-tl-wait"));

        static string Rule(string css, string name) => System.Text.RegularExpressions.Regex.Match(css, $@"(?m)^\.{name} \{{([^}}]*)\}}").Groups[1].Value;
    }

    private static string Seconds(Span span) => $"{span.Length:0.###} s";

    private sealed record Span(MarkKind Kind, double Length)
    {
        public bool Open { get; init; }
    }

    private sealed class Timeline
    {
        private readonly Guid _segment = Guid.NewGuid();
        private readonly List<AgentSlotView> _slots = [];
        private readonly List<List<Span>> _rows = [];
        private Then _last = Then.Continue;
        private DateTimeOffset _openFrom;
        private bool _waiting;

        public enum Then
        {
            Continue,
            Delay,
            DelayThenHold,
            Complete,
        }

        public DateTimeOffset Clock { get; private set; } = Fixtures.T0;

        public DateTimeOffset Now { get; private set; }

        private static DateTimeOffset Plus(DateTimeOffset at, double seconds) => at.AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

        public static Timeline Generate(Random random, bool waiting = false)
        {
            var timeline = new Timeline();
            var steps = random.Next(1, 12);
            for (var i = 0; i < steps; i++)
            {
                var then = (waiting || i < steps - 1) ? (Then)random.Next(3) : Then.Complete;
                timeline.Step(
                    random.Next(2) == 0 ? 0 : Length(random), Length(random), then, Length(random), random.Next(2) == 0 ? Length(random) : 0.001);
            }
            if (waiting)
            {
                timeline.Wait(Length(random));
            }
            else if (timeline._last != Then.Complete)
            {
                timeline.Step(0, Length(random), Then.Complete);
            }
            return timeline;
        }

        private static double Length(Random random) => Math.Round(Math.Pow(10, random.NextDouble() * 8.5 - 3), 3) switch
        {
            < 0.001 => 0.001,
            var seconds => seconds,
        };

        public void Step(double queued, double ran, Then then, double waited = 0, double held = 0)
        {
            var behindWait = _last is Then.Delay or Then.DelayThenHold;
            var queuedAt = Clock;
            var started = behindWait ? Clock : Plus(Clock, queued);
            var ended = Plus(started, ran);
            var decision = then switch
            {
                Then.Complete => (Decide)new Decide.Complete(),
                Then.Continue => new Decide.Continue("Check"),
                _ => new Decide.Delay(Plus(ended, waited), "Check"),
            };
            _slots.Add(Slot(Status.Committed, decision, queuedAt, started, ended));
            _rows.Add(behindWait || queued == 0 ? [new(MarkKind.Run, ran)] : [new(MarkKind.Queue, queued), new(MarkKind.Run, ran)]);
            Clock = ended;
            _last = then;
            if (then is Then.Delay or Then.DelayThenHold)
            {
                var until = Plus(ended, waited);
                _slots.Add(Pass(new Decide.Release(until, "Check"), ended));
                _rows.Add([new(MarkKind.Wait, waited)]);
                Clock = until;
                if (then == Then.DelayThenHold)
                {
                    _slots.Add(Slot(Status.Committed, new Decide.Hold(AgentWaitReason.Quarantined, Guid.NewGuid()), Clock, Clock, Clock));
                    _rows.Add([new(MarkKind.Wait, held)]);
                    Clock = Plus(Clock, held);
                }
            }
            Now = Clock;
        }

        public void Wait(double waited)
        {
            Step(0, 0.001, Then.Delay, waited: waited);
            _openFrom = Plus(Clock, -waited);
            _rows[^1] = [new(MarkKind.Wait, waited) { Open = true }];
            _slots.Add(Slot(Status.Queued, null, Clock, null, null));
            _rows.Add([]);
            _waiting = true;
        }

        public TimelineView Build(DateTimeOffset now)
        {
            var run = Fixtures.Run(new SlotChain(Fixtures.T0, _segment), _waiting ? AgentRunStatus.Waiting : AgentRunStatus.Completed) with
            {
                EndedAt = _waiting ? null : Clock,
                Wait = _waiting ? new AgentWait(AgentWaitReason.Delay, Clock.AddDays(30)) : null,
            };
            return AgentTimeline.Build(run, _slots, AgentSteps.Build(_slots, showSystem: false, limit: null), NoAttempts, null, now, compress: true, showSystem: false);
        }

        public List<(Span Span, double Drawn)> DrawnSpans(TimelineView view)
        {
            var lines = view.Rows.OfType<TimelineRow.Line>().ToList();
            Assert.Equal(_rows.Count, lines.Count);
            var spans = new List<(Span, double)>();
            for (var i = 0; i < lines.Count; i++)
            {
                var marks = lines[i].Marks.Where(m => m.Kind is MarkKind.Queue or MarkKind.Run or MarkKind.Wait).ToList();
                Assert.Equal(_rows[i].Select(s => s.Kind), marks.Select(m => m.Kind));
                spans.AddRange(_rows[i].Zip(marks, (span, mark) => (span.Open ? span with { Length = (Now - _openFrom).TotalSeconds } : span, mark.Width)));
            }
            return spans;
        }

        // The least share the waits can take and still keep a longer span drawn no narrower: each compressed wait at the
        // longest span in live time that is no longer than it (or at its own length when none is), an open wait at the longest
        // span of all. Computed from the generated lengths alone, not from the drawn view.
        public double ShareTheOrderingNeeds()
        {
            var spans = _rows.SelectMany(r => r).ToList();
            var live = spans.Where(s => s.Kind != MarkKind.Wait || (!s.Open && s.Length <= AgentTimeScale.IdleGap.TotalSeconds)).Select(s => s.Length).ToList();
            var floors = spans.Where(s => s.Kind == MarkKind.Wait && (s.Open || s.Length > AgentTimeScale.IdleGap.TotalSeconds))
                .Select(s => s.Open ? live.Max() : live.Where(l => l <= s.Length).DefaultIfEmpty(s.Length).Max())
                .Sum();
            return floors == 0 ? 0 : 100 * floors / (live.Sum() + floors);
        }

        private AgentSlotView Slot(Status status, Decide? decision, DateTimeOffset queued, DateTimeOffset? started, DateTimeOffset? ended) => new()
        {
            ExecutionId = Guid.NewGuid(),
            Segment = _segment,
            Kind = AgentSlotKind.Node,
            Node = "Check",
            Status = status,
            Attempts = status == Status.Queued ? 0 : 1,
            DueAt = queued,
            QueuedAt = queued,
            StartedAt = started,
            EndedAt = ended,
            Decision = decision,
        };

        private AgentSlotView Pass(Decide decision, DateTimeOffset at) => Slot(Status.Committed, decision, at, at, at) with { Kind = AgentSlotKind.PassThrough, Node = null };

        public override string ToString() => string.Join(" | ", _rows.Select(r => string.Join(" + ", r.Select(s => $"{s.Kind} {s.Length:0.###}s"))));
    }
}
