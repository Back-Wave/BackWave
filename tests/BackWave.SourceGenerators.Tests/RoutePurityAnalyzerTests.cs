using Microsoft.CodeAnalysis;

namespace BackWave.SourceGenerators.Tests;

public sealed class RoutePurityAnalyzerTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using BackWave.Pro.Agents;

        namespace Demo;

        public sealed record Finding(decimal Score, string Source = "web");

        public sealed record ResearchState(
            int Round,
            List<Finding> Findings,
            DateTime LastFoundAt,
            DateTime Deadline,
            bool IsSufficient,
            bool PastDeadline,
            Dictionary<string, int>? Votes = null,
            Status Status = Status.Open);

        public enum Status { Open, Done }

        public sealed record Go(int Steps);

        public sealed class Graph<TState>
        {
            public Graph<TState> Until([AgentRoute] Func<TState, bool> done) => this;

            public Graph<TState> When([AgentRoute] Func<TState, bool> condition) => this;

            public Graph<TState> OnSignal<TSignal>([AgentRoute] Func<TState, TSignal, TState> fold) => this;

            public Graph<TState> Then(Func<TState, bool> notARoute) => this;
        }

        """;

    [Fact]
    public void TheFollowupExamples_GiveExactlyTheirDiagnostics()
    {
        var diagnostics = Run("""
            public interface IFeatureFlags { bool IsOn(string name); }

            public static class Scoring
            {
                public static bool IsEnough(ResearchState s) => s.Findings.Count >= 3 && s.Findings.All(f => f.Score > 0.5m);
            }

            public sealed class Routes(IFeatureFlags featureFlags)
            {
                private readonly IFeatureFlags _featureFlags = featureFlags;

                public void Build(Graph<ResearchState> g)
                {
                    var cutoff = DateTime.UtcNow.AddHours(-1);

                    g.Until(s => s.IsSufficient)
                     .Until(s => s.Findings.Count(f => f.Score > 0.8m) >= 3)
                     .Until(s => s is { Round: > 5 } or { Findings.Count: > 50 })
                     .Until(s => Scoring.IsEnough(s))

                     .Until(s => s.LastFoundAt < cutoff)
                     .Until(s => DateTime.UtcNow > s.Deadline)
                     .When(s => _featureFlags.IsOn("fast-refund"))
                     .Until(s => s.Findings.Remove(s.Findings[0]));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0027 'cutoff': The route captures 'cutoff'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0027 '_featureFlags': The route captures 'this'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0029 's.Findings.Remove(s.Findings[0])': The route changes state (List.Remove). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheAllowedForms_GiveNoDiagnostic()
    {
        var diagnostics = Run("""
            public static class Limits
            {
                public const int MaxRounds = 5;
                public static readonly TimeSpan Window = TimeSpan.FromHours(1);
                public static readonly ImmutableHashSet<string> Trusted = ImmutableHashSet.Create("docs", "web");
            }

            public static class Routes
            {
                public static bool IsDone(ResearchState s) => s.Round >= Limits.MaxRounds;

                public static Graph<ResearchState> RetryUntil(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done) =>
                    g.Until(done);

                public static void Build(Graph<ResearchState> g, Graph<int> counts)
                {
                    g.Until(s => s with { Round = s.Round + 1 } is { Round: > 3 })
                     .Until(s =>
                     {
                         var next = s with { IsSufficient = true };
                         var total = 0;
                         foreach (var f in s.Findings) { total += 1; }
                         total++;
                         return next.IsSufficient && total > 2;
                     })
                     .Until(s => new ResearchState(s.Round, [.. s.Findings], s.LastFoundAt, s.Deadline, true, false).IsSufficient)
                     .Until(s => new List<Finding> { new(1m) }.Count > s.Round)
                     .Until(s => new Dictionary<string, int> { ["a"] = 1 }.ContainsKey(s.Findings[0].Source))
                     .Until(s => s.Round > Limits.MaxRounds && s.Status == Status.Done)
                     .Until(s => s.Deadline - s.LastFoundAt > Limits.Window && s.Findings.All(f => Limits.Trusted.Contains(f.Source)))
                     .Until(s => s.Votes is { } votes && votes.TryGetValue("yes", out var yes) && yes > 2)
                     .Until(s => s.Findings[0] == new Finding(1m) && s.Findings[0].Equals(s.Findings[^1]))
                     .Until(s => string.Join(",", s.Findings.Select(f => f.Source)).Length > Math.Max(3, s.Round))
                     .Until(s => $"{s.Round}:{s.Status}".StartsWith("3") || s.Round switch { 1 => true, _ => false })
                     .Until(s => s.Deadline > DateTime.MinValue && s.Deadline.AddDays(1) > s.LastFoundAt)
                     .Until(s => s.Status.ToString() == nameof(Status.Done) || s.Round.Equals(4))
                     .Until(IsDone)
                     .Until(s => s.Findings.Select(f => new { f.Source, Big = f.Score > 1m }).Any(x => x.Source == "web" && !x.Big))
                     .Until(s => s.Round.GetHashCode() > 0 && s.Status.GetHashCode() >= 0)
                     .RetryUntil(s => s.IsSufficient)
                     .Until(delegate (ResearchState s) { return s.Round > 2; })
                     .Until(static s => Local(s))
                     .Until(s =>
                     {
                         bool Inner(int round) => round > s.Round;
                         return Inner(3);
                     })
                     .OnSignal<Go>((s, go) => s with { Round = s.Round + go.Steps, Findings = [.. s.Findings, new(0.5m)] });

                    counts.Until(n => n > Limits.MaxRounds).OnSignal<string>((n, text) => n + text.Length);

                    static bool Local(ResearchState s) => s.Findings.Any();
                }
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void AParameterWithoutAgentRoute_IsNotChecked()
    {
        var diagnostics = Run("""
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) => g.Then(s => DateTime.UtcNow > s.Deadline);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void BW0027_CapturesAParameterAStaticFieldAndThis()
    {
        var diagnostics = Run("""
            public static class Counters
            {
                public static int Seen;
                public static readonly List<string> Blocked = ["spam"];
                public static readonly TimeSpan Window;

                static Counters() { Window = TimeSpan.FromMinutes(1); }
            }

            public sealed class Routes
            {
                private bool Done(ResearchState s) => s.IsSufficient;

                public void Build(Graph<ResearchState> g, int limit)
                {
                    g.Until(s => s.Round > limit)
                     .Until(s => s.Round > Counters.Seen)
                     .Until(s => Counters.Blocked.Contains(s.Findings[0].Source))
                     .Until(s => s.Deadline - s.LastFoundAt > Counters.Window)
                     .Until(Done)
                     .Until(IsOver);

                    bool IsOver(ResearchState s) => s.Round > limit;
                }
            }
            """);

        Assert.Equal(
            [
                "BW0027 'limit': The route captures 'limit'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0027 'Counters.Seen': The route captures 'Counters.Seen'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 'Counters.Blocked': The route captures 'Counters.Blocked'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 'Counters.Window': The route captures 'Counters.Window'. A route can read only its state. Give it an initializer where it is declared, because the analyzer does not read a static constructor.",
                "BW0027 'Done': The route captures 'this'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0027 'IsOver' at 'limit': The route captures 'limit' through IsOver. A route can read only its state. Write the value into the state in a node, then read it here.",
            ],
            diagnostics);
    }

    [Fact]
    public void BW0028_ReadsTheClockRandomIoAndTheEnvironment()
    {
        var diagnostics = Run("""
            public static class Clock
            {
                public static readonly DateTime Started = DateTime.UtcNow;
            }

            public sealed record Stamp(string Note)
            {
                public DateTime At { get; } = DateTime.Now;
            }

            public static class Routes
            {
                public static bool IsLate(ResearchState s) => Environment.TickCount64 > s.Round;

                public static void Build(Graph<ResearchState> g)
                {
                    g.Until(s => new Random().Next() > s.Round)
                     .Until(s => Guid.NewGuid() != Guid.Empty)
                     .Until(s => System.IO.File.Exists(s.Findings[0].Source))
                     .Until(s => Environment.GetEnvironmentVariable("FAST") == "1")
                     .Until(s => System.Diagnostics.Stopwatch.GetTimestamp() > 0)
                     .Until(s => IsLate(s))
                     .Until(s => s.LastFoundAt > Clock.Started)
                     .Until(s => new Stamp("x").Note.Length > s.Round)
                     .Until(s => s.Findings[0].Source.GetHashCode() % 2 == 0)
                     .Until(s => s.Deadline.ToLocalTime().Hour > 17)
                     .RetryUntil(s => DateTime.UtcNow > s.Deadline);
                }

                public static Graph<ResearchState> RetryUntil(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done) =>
                    g.Until(done);
            }
            """);

        Assert.Equal(
            [
                "BW0028 'new Random()': The route reads a random source (new Random). A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'Guid.NewGuid()': The route reads a random source (Guid.NewGuid). A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'System.IO.File.Exists(s.Findings[0].Source)': The route reads I/O (File.Exists). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'Environment.GetEnvironmentVariable(\"FAST\")': The route reads the environment (Environment.GetEnvironmentVariable). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'System.Diagnostics.Stopwatch.GetTimestamp()': The route reads the clock (Stopwatch.GetTimestamp). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'IsLate(s)' at 'Environment.TickCount64': The route reads the clock (Environment.TickCount64) through Routes.IsLate. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'Clock.Started' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Clock.Started. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'new Stamp(\"x\")' at 'DateTime.Now': The route reads the clock (DateTime.Now) through new Stamp. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 's.Findings[0].Source.GetHashCode()': The route reads a hash seeded per process (String.GetHashCode). A rerun would route differently. Compare the values instead, or compute a stable key in a node and store it in the state.",
                "BW0028 's.Deadline.ToLocalTime()': The route reads the environment (DateTime.ToLocalTime). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void BW0029_WritesAFieldAPropertyOrACollection()
    {
        var diagnostics = Run("""
            public sealed class Mutable
            {
                public int Count;
                public int Total { get; set; }
                public List<int> Items { get; } = [];
                public event EventHandler? Changed;

                public bool Bump() => ++Count > 3;
            }

            public static class Routes
            {
                public static void Build(Graph<Mutable> g)
                {
                    g.Until(m => (m.Total = 3) > 2)
                     .Until(m => m.Count++ > 2)
                     .Until(m => (m.Total += 1) > 2)
                     .Until(m => { m.Items.Add(1); return true; })
                     .Until(m => { m.Changed += (_, _) => { }; return true; })
                     .Until(m => m.Bump())
                     .Until(m => int.TryParse("1", out m.Count));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'm.Total = 3': The route changes state (Mutable.Total). Return a new value with 'with' in a node.",
                "BW0029 'm.Count++': The route changes state (Mutable.Count). Return a new value with 'with' in a node.",
                "BW0029 'm.Total += 1': The route changes state (Mutable.Total). Return a new value with 'with' in a node.",
                "BW0029 'm.Items.Add(1)': The route changes state (List.Add). Return a new value with 'with' in a node.",
                "BW0029 'm.Changed += (_, _) => { }': The route changes state (Mutable.Changed). Return a new value with 'with' in a node.",
                "BW0029 'm.Bump()' at '++Count': The route changes state (Mutable.Count) through Mutable.Bump. Return a new value with 'with' in a node.",
                "BW0029 'out m.Count': The route changes state (Mutable.Count). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void BW0030_BlocksOnATaskAThreadALockOrInterlocked()
    {
        var diagnostics = Run("""
            public sealed record Pending(Task<bool> Answer, ValueTask<int> Count);

            public static class Routes
            {
                public static void Build(Graph<Pending> g)
                {
                    g.Until(p => p.Answer.Result)
                     .Until(p => { p.Answer.Wait(); return true; })
                     .Until(p => p.Answer.GetAwaiter().GetResult())
                     .Until(p => p.Count.Result > 0)
                     .Until(p => { Thread.Sleep(1); return true; })
                     .Until(p => { lock (p) { return true; } })
                     .Until(p => { var n = 0; return Interlocked.Increment(ref n) > 3; })
                     .Until(p => { var stack = ImmutableStack<int>.Empty; ImmutableInterlocked.Push(ref stack, 1); return true; });
                }
            }
            """);

        Assert.Equal(
            [
                "BW0030 'p.Answer.Result': The route blocks (Task.Result). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'p.Answer.Wait()': The route blocks (Task.Wait). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'p.Answer.GetAwaiter()': The route blocks (Task.GetAwaiter). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'p.Count.Result': The route blocks (ValueTask.Result). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'Thread.Sleep(1)': The route blocks (Thread.Sleep). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'lock (p) { return true; }': The route blocks (lock). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'Interlocked.Increment(ref n)': The route blocks (Interlocked.Increment). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'ImmutableInterlocked.Push(ref stack, 1)': The route blocks (ImmutableInterlocked.Push). A route must return at once. Await the work in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void BW0031_CallsCodeTheAnalyzerCannotSee()
    {
        var diagnostics = Run("""
            public interface IScore { bool High(ResearchState s); }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g, IScore score, Func<ResearchState, bool> stored)
                {
                    g.Until(s => System.Text.RegularExpressions.Regex.IsMatch(s.Findings[0].Source, "^w"))
                     .Until(s => Use(s).High(s))
                     .Until(stored)
                     .Until(score is null ? s => true : s => false);
                }

                private static IScore Use(ResearchState s) => throw new InvalidOperationException();
            }
            """);

        Assert.Equal(
            [
                "BW0031 'System.Text.RegularExpressions.Regex.IsMatch(s.Findings[0].Source, \"^w\")': The route calls 'Regex.IsMatch', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
                "BW0031 'Use(s).High(s)': The route calls 'IScore.High', which has no body the analyzer can read. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
                "BW0031 'stored': The route calls 'stored', which is a delegate value the analyzer cannot read. Pass a lambda or a method group.",
                "BW0031 'score is null ? s => true : s => false': The route calls 'score is null ? s => true : s => false', which is a delegate value the analyzer cannot read. Pass a lambda or a method group.",
            ],
            diagnostics);
    }

    [Fact]
    public void BW0031_AChainOfFourCallsPasses_AndAChainOfFiveFails()
    {
        var diagnostics = Run("""
            public static class Chain
            {
                public static bool One(ResearchState s) => Two(s);
                public static bool Two(ResearchState s) => Three(s);
                public static bool Three(ResearchState s) => Four(s);
                public static bool Four(ResearchState s) => s.Round > 3;

                public static bool A(ResearchState s) => B(s);
                public static bool B(ResearchState s) => C(s);
                public static bool C(ResearchState s) => D(s);
                public static bool D(ResearchState s) => E(s);
                public static bool E(ResearchState s) => s.Round > 3;

                public static bool Loop(ResearchState s, int n) => n <= 0 ? s.IsSufficient : Loop(s, n - 1);
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g)
                {
                    g.Until(s => Chain.One(s))
                     .Until(s => Chain.A(s))
                     .Until(Chain.A)
                     .Until(s => Chain.Loop(s, 3));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0031 'Chain.A(s)' at 'E(s)': The route calls 'Chain.E' through Chain.A > Chain.B > Chain.C > Chain.D, which is more than four calls deep. Mark a method on the path [AgentPure] if it is pure, or call it in a node and store the result in the state.",
                "BW0031 'Chain.A' at 'E(s)': The route calls 'Chain.E' through Chain.A > Chain.B > Chain.C > Chain.D, which is more than four calls deep. Mark a method on the path [AgentPure] if it is pure, or call it in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void AgentPure_IsTrusted_InTheSameCompilation()
    {
        var diagnostics = Run("""
            public static class Scoring
            {
                [AgentPure]
                public static bool LooksLikeOrderId(string text) => OrderId.IsMatch(text);

                private static readonly System.Text.RegularExpressions.Regex OrderId = new("^ord-[0-9]+$");
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.When(s => Scoring.LooksLikeOrderId(s.Findings[0].Source)).When(s => Scoring.LooksLikeOrderId("x"));
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void AStateTypeInAnotherAssembly_ReadsItsPropertiesAndRecordMembers_AndTrustsItsAgentPureMethods()
    {
        var library = AnalyzerHarness.Library("StateLibrary", """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using BackWave.Pro.Agents;

            namespace Lib;

            public sealed record Ticket(string Id, int Priority, IReadOnlyList<string> Tags, DateTimeOffset OpenedAt)
            {
                public bool IsUrgent => Priority > 3 && Tags.Contains("urgent");

                public int Weight() => Priority * Tags.Count;

                [AgentPure]
                public bool Mentions(string tag) => Tags.Contains(tag);
            }

            public static class TicketRules
            {
                [AgentPure]
                public static bool IsStale(Ticket t, DateTimeOffset asOf) => asOf - t.OpenedAt > TimeSpan.FromDays(7);

                public static bool Unmarked(Ticket t) => t.Priority > 1;
            }
            """);

        var diagnostics = Run(
            """
            public static class Routes
            {
                public static void Build(Graph<Lib.Ticket> g)
                {
                    g.Until(t => t.IsUrgent && t.Priority > 2 && t.Tags.Contains("vip") && t.Tags.Count > 1)
                     .Until(t => t with { Priority = 1 } == t && t.Equals(t) && t.ToString().Length > 0)
                     .Until(t => t is { Id.Length: > 3, OpenedAt.Year: > 2000 })
                     .Until(t => t.Mentions("x") && Lib.TicketRules.IsStale(t, t.OpenedAt))
                     .Until(t => t.Weight() > 3)
                     .Until(Lib.TicketRules.Unmarked);
                }
            }
            """,
            library);

        Assert.Equal(
            [
                "BW0031 't.Weight()': The route calls 'Ticket.Weight', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
                "BW0031 'Lib.TicketRules.Unmarked': The route calls 'TicketRules.Unmarked', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    [Fact]
    public void AHelperInTheSameCompilation_IsCheckedByTheSameRules()
    {
        var diagnostics = Run("""
            public sealed record Window(DateTime From, DateTime To)
            {
                public bool Contains(DateTime at) => at >= From && at <= To;

                public bool IsOpen => Contains(DateTime.UtcNow);
            }

            public sealed record Shift(Window Hours, int Staff);

            public static class Routes
            {
                public static void Build(Graph<Shift> g)
                {
                    g.Until(s => s.Hours.Contains(s.Hours.From.AddHours(1)))
                     .Until(s => s.Hours.IsOpen);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 's.Hours.IsOpen' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Window.IsOpen. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void ConstructorsStaticPropertiesAndLocalFunctions_AreCheckedByTheSameRules()
    {
        var diagnostics = Run("""
            public sealed class Score
            {
                public Score(int points) { Points = points; Total += points; _seen = points > 0; }

                public Score(string text) : this(text.Length) { }

                public Score() { Points = DateTime.UtcNow.Second; }

                public int Points { get; }
                public int Total { get; private set; }
                private readonly bool _seen;
            }

            public static class Settings
            {
                public static int Limit { get; set; } = 3;
                public static TimeSpan Window { get; } = TimeSpan.FromMinutes(5);
                public static int Doubled => Window.Minutes * 2;
            }

            public sealed class Routes
            {
                private readonly int _floor = 1;

                public void Build(Graph<ResearchState> g)
                {
                    g.Until(s => new Score(s.Round).Points > 2 && new Score("abc").Total > 0)
                     .Until(s => new Score().Points > 2)
                     .Until(s => s.Round > Settings.Limit)
                     .Until(s => s.Round > Settings.Window.Minutes + Settings.Doubled)
                     .Until(AboveFloor);

                    bool AboveFloor(ResearchState s) => s.Round > _floor;
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'new Score()' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through new Score. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0027 'Settings.Limit': The route captures 'Settings.Limit'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 'AboveFloor' at '_floor': The route captures 'this' through AboveFloor. A route can read only its state. Write the value into the state in a node, then read it here.",
            ],
            diagnostics);
    }

    [Fact]
    public void AVirtualOrInterfaceCall_ChecksEveryOverrideInTheCompilation()
    {
        var diagnostics = Run("""
            public interface IGate { bool Open(int round); }

            public abstract record Step
            {
                public abstract bool Done { get; }
                public virtual bool Ready() => true;
            }

            public sealed record Approve(bool Signed) : Step
            {
                public override bool Done => Signed;
            }

            public sealed record Wait(DateTime Until) : Step
            {
                public override bool Done => DateTime.UtcNow > Until;
                public override bool Ready() => Environment.ProcessorCount > 1;
            }

            public sealed record Flow(Step Current, IGate Gate, IGate? Unknown = null);

            public sealed class EveryOther : IGate { public bool Open(int round) => round % 2 == 0; }

            public static class Routes
            {
                public static void Build(Graph<Flow> g)
                {
                    g.Until(f => f.Current.Done)
                     .Until(f => f.Current.Ready())
                     .Until(f => f.Gate.Open(3));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'f.Current.Done' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Wait.Done. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'f.Current.Ready()' at 'Environment.ProcessorCount': The route reads the environment (Environment.ProcessorCount) through Wait.Ready. A rerun would route differently. Read the value in a node and store it in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void PureOverridesBaseCallsAndCompilerWrittenRecordMembers_GiveNoDiagnostic()
    {
        var diagnostics = Run("""
            public abstract record Step(string Name)
            {
                public virtual bool Ready() => Name.Length > 0;
                public abstract bool Done { get; }
                public override string ToString() => Name;
                public virtual bool Equals(Step? other) => other is not null && other.Name == Name;
                public override int GetHashCode() => Name.Length;
            }

            public sealed record Approve(string Name, bool Signed) : Step(Name)
            {
                public override bool Ready() => base.Ready() && Signed;
                public override bool Done => Signed;
            }

            public sealed record Group(string Name, ImmutableArray<Step> Children) : Step(Name)
            {
                public override bool Ready() => base.Ready() && Children.All(c => c.Ready());
                public override bool Done => Children.All(c => c.Done);
            }

            public sealed record Flow(Step Current, ImmutableArray<Finding> Items, DateTime At, Guid Id);

            public static class Routes
            {
                public static void Build(Graph<Flow> g)
                {
                    g.Until(f => f.Current.Ready() && f.Current.Done)
                     .Until(f => f.Current.ToString() == "x" || f.Current.Equals(f.Current))
                     .Until(f => f.Items.Any(i => i.Score > 1m) && f.Items.Where(i => i.Source == "web").Select(i => i.Score).First() > 0m)
                     .Until(f => f.At.GetHashCode() + f.Id.GetHashCode() + f.At.TimeOfDay.GetHashCode() > 0);
                }
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ManyOverridesThatCallTheirBase_AreReadOncePerOverride()
    {
        var overrides = string.Join("\n", Enumerable.Range(0, 12).Select(i =>
            $"public sealed class Rule{i} : Rule {{ public override bool IsValid(ResearchState s) => base.IsValid(s) && s.Round > {i}; }}"));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var diagnostics = Run($$"""
            public abstract class Rule { public virtual bool IsValid(ResearchState s) => s.IsSufficient; }

            {{overrides}}

            public sealed record Checked(ResearchState State, Rule Rule);

            public static class Routes
            {
                public static void Build(Graph<Checked> g) => g.Until(c => c.Rule.IsValid(c.State));
            }
            """);

        Assert.Empty(diagnostics);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The analysis took {watch.Elapsed}.");
    }

    [Fact]
    public void ARouteParameterThatTheWrapperReassigns_IsNotPassedOn()
    {
        var diagnostics = Run("""
            public static class Routes
            {
                public static Graph<ResearchState> Late(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done)
                {
                    done = s => DateTime.UtcNow > s.Deadline;
                    return g.Until(done);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0031 'done': The route calls 'done', which is a delegate value the analyzer cannot read. Pass a lambda or a method group.",
            ],
            diagnostics);
    }

    [Fact]
    public void AnAbstractMemberThatNothingHereImplements_IsBW0031()
    {
        var diagnostics = Run("""
            public abstract record Step { public abstract bool Done { get; } }

            public sealed record Flow(Step Current);

            public static class Routes
            {
                public static void Build(Graph<Flow> g) => g.Until(f => f.Current.Done);
            }
            """);

        Assert.Equal(
            [
                "BW0031 'f.Current.Done': The route calls 'Step.Done', which has no body the analyzer can read. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    [Fact]
    public void ACycleReachedAtTheDepthLimit_GivesTheSameFindings_WhicheverRouteIsCheckedFirst()
    {
        const string cycle = """
            public static class Cyc
            {
                public static bool X(ResearchState s) => B(s);
                public static bool B(ResearchState s) => C(s);
                public static bool C(ResearchState s) => D(s);
                public static bool D(ResearchState s) => E(s);
                public static bool E(ResearchState s) => s.Round > 9 || B(s);
            }

            """;

        var alone = Run(cycle + """
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) => g.Until(s => Cyc.E(s));
            }
            """);
        var afterX = Run(cycle + """
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) => g.Until(s => Cyc.X(s)).Until(s => Cyc.E(s));
            }
            """);

        Assert.Empty(alone);
        Assert.Equal(
            [
                "BW0031 'Cyc.X(s)' at 'E(s)': The route calls 'Cyc.E' through Cyc.X > Cyc.B > Cyc.C > Cyc.D, which is more than four calls deep. Mark a method on the path [AgentPure] if it is pure, or call it in a node and store the result in the state.",
            ],
            afterX);
    }

    [Fact]
    public void AnAttributeOfTheSameNameInAnotherNamespace_IsNotARoute()
    {
        var other = """
            using System;

            namespace Other;

            [AttributeUsage(AttributeTargets.Parameter)]
            public sealed class AgentRouteAttribute : Attribute;

            public static class Builder
            {
                public static void Until([AgentRoute] Func<int, bool> done) { }

                public static void Build() => Until(n => DateTime.UtcNow.Year > n);
            }
            """;
        var diagnostics = AnalyzerHarness.Run(new RoutePurityAnalyzer(), [Prelude, other]);

        Assert.Empty(diagnostics);
    }

    private static string[] Run(string source, params MetadataReference[] references) =>
        AnalyzerHarness.Run(new RoutePurityAnalyzer(), [Prelude + source], references)
            .Select(Describe)
            .ToArray();

    private static string Describe(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
        var origin = diagnostic.AdditionalLocations.Count == 0
            ? ""
            : $" at '{diagnostic.AdditionalLocations[0].SourceTree!.ToString().Substring(diagnostic.AdditionalLocations[0].SourceSpan.Start, diagnostic.AdditionalLocations[0].SourceSpan.Length)}'";
        return $"{diagnostic.Id} '{span}'{origin}: {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
