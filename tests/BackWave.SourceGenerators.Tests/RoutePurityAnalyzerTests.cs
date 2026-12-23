using Microsoft.CodeAnalysis;

namespace BackWave.SourceGenerators.Tests;

public sealed class RoutePurityAnalyzerTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Collections.ObjectModel;
        using System.Globalization;
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Text;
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
    public void TheAllowedForms_AreAllowed_AndTheSameFormsOverASourceOfChangeAreBW0028()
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

                public static bool IsLate(ResearchState s) => DateTime.Now > s.Deadline;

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

                    g.RetryUntil(s => DateTime.UtcNow > s.Deadline)
                     .Until(delegate (ResearchState s) { return Environment.TickCount > s.Round; })
                     .Until(static s => Random.Shared.Next() > s.Round)
                     .OnSignal<Go>((s, go) => s with { Round = Guid.NewGuid().GetHashCode() })
                     .Until(IsLate)
                     .Until(static s => LocalLate(s))
                     .Until(s =>
                     {
                         bool Late(int round) => DateTimeOffset.UtcNow.Second > round;
                         return Late(3);
                     });
                    counts.Until(n => System.Diagnostics.Stopwatch.GetTimestamp() > n);

                    static bool Local(ResearchState s) => s.Findings.Any();
                    static bool LocalLate(ResearchState s) => TimeProvider.System.GetUtcNow().Second > s.Round;
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'Environment.TickCount': The route reads the clock (Environment.TickCount). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'Random.Shared': The route reads a random source (Random.Shared). A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'Guid.NewGuid()': The route reads a random source (Guid.NewGuid). A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'IsLate' at 'DateTime.Now': The route reads the clock (DateTime.Now) through Routes.IsLate. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'LocalLate(s)' at 'TimeProvider.System': The route reads the clock (TimeProvider.System) through LocalLate. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'Late(3)' at 'DateTimeOffset.UtcNow': The route reads the clock (DateTimeOffset.UtcNow) through Late. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'System.Diagnostics.Stopwatch.GetTimestamp()': The route reads the clock (Stopwatch.GetTimestamp). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void AParameterWithoutAgentRoute_IsNotChecked()
    {
        var diagnostics = Run("""
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Then(s => DateTime.UtcNow > s.Deadline).Until(s => DateTime.UtcNow > s.Deadline);
            }
            """);

        Assert.Equal(["BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout."], diagnostics);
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
                public static readonly int Zero;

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
                     .Until(s => s.Round > Counters.Zero)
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
                "BW0027 'Counters.Window': The route captures 'Counters.Window'. A route can read only its state. Set it only in an initializer where it is declared, because the analyzer does not read a static constructor.",
                "BW0027 'Done': The route captures 'this'. A route can read only its state. Make the method static if it does not read the instance, or write the value into the state in a node, then read it here.",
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

                public static bool Unmarked(string text) => OrderId.IsMatch(text);

                private static readonly System.Text.RegularExpressions.Regex OrderId = new("^ord-[0-9]+$");
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.When(s => Scoring.LooksLikeOrderId(s.Findings[0].Source)).When(s => Scoring.LooksLikeOrderId("x"))
                     .When(s => Scoring.Unmarked("x"));
            }
            """);

        Assert.Equal(
            [
                "BW0027 'Scoring.Unmarked(\"x\")' at 'OrderId': The route captures 'Scoring.OrderId' through Scoring.Unmarked. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
            ],
            diagnostics);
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

            public sealed class Clocked : IGate { public bool Open(int round) => DateTime.UtcNow.Second > round; }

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
                "BW0028 'f.Gate.Open(3)' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Clocked.Open. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void PureOverridesBaseCallsAndCompilerWrittenRecordMembers_AreAllowed()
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

            public abstract record Timed(string Name) { public virtual bool Ready() => Name.Length > 0; }

            public sealed record Late(string Name) : Timed(Name) { public override bool Ready() => base.Ready() && DateTime.UtcNow.Hour > 1; }

            public sealed record Flow(Step Current, ImmutableArray<Finding> Items, DateTime At, Guid Id, Timed Timer);

            public static class Routes
            {
                public static void Build(Graph<Flow> g)
                {
                    g.Until(f => f.Current.Ready() && f.Current.Done)
                     .Until(f => f.Current.ToString() == "x" || f.Current.Equals(f.Current))
                     .Until(f => f.Items.Any(i => i.Score > 1m) && f.Items.Where(i => i.Source == "web").Select(i => i.Score).First() > 0m)
                     .Until(f => f.At.GetHashCode() + f.Id.GetHashCode() + f.At.TimeOfDay.GetHashCode() > 0)
                     .Until(f => f.Timer.Ready());
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'f.Timer.Ready()' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Late.Ready. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void ManyOverridesThatCallTheirBase_AreReadOncePerOverride()
    {
        var overrides = string.Join("\n", Enumerable.Range(0, 12).Select(i =>
            $"public sealed class Rule{i} : Rule {{ public override bool IsValid(ResearchState s) => base.IsValid(s) && s.Round > {i}; }}"));
        var diagnostics = Run($$"""
            public abstract class Rule { public virtual bool IsValid(ResearchState s) => s.IsSufficient; }

            {{overrides}}

            public sealed record Checked(ResearchState State, Rule Rule);

            public static class Routes
            {
                public static void Build(Graph<Checked> g) =>
                    g.Until(c => c.Rule.IsValid(c.State)).Until(c => DateTime.UtcNow > c.State.Deadline);
            }
            """);

        Assert.Equal(["BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout."], diagnostics);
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
        var beforeX = Run(cycle + """
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) => g.Until(s => Cyc.E(s)).Until(s => Cyc.X(s));
            }
            """);

        string[] deep =
        [
            "BW0031 'Cyc.X(s)' at 'E(s)': The route calls 'Cyc.E' through Cyc.X > Cyc.B > Cyc.C > Cyc.D, which is more than four calls deep. Mark a method on the path [AgentPure] if it is pure, or call it in a node and store the result in the state.",
        ];
        Assert.Empty(alone);
        Assert.Equal(deep, afterX);
        Assert.Equal(deep, beforeX);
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
        var real = """
            using System;

            namespace Demo;

            public static class Real
            {
                public static void Build(Graph<int> g) => g.Until(n => DateTime.UtcNow.Year > n);
            }
            """;
        var diagnostics = AnalyzerHarness.Run(new RoutePurityAnalyzer(), [Prelude, other, real]).Select(Describe);

        Assert.Equal(["BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout."], diagnostics);
    }

    [Fact]
    public void TypicalRoutesOverStatusCodesEnumsStringsDatesCollectionsAndRecords_AreAllowed()
    {
        var diagnostics = Run("""
            public enum Tier { Free, Pro, Enterprise }

            [Flags]
            public enum Perm { None = 0, Read = 1, Write = 2 }

            public readonly record struct Money(decimal Amount, string Currency);

            public sealed record Call(
                HttpStatusCode Status, int Code, string Url, string ContentType, string FileName, Tier Tier, Perm Perms,
                DateTime At, DateTimeOffset Due, TimeSpan Elapsed, DateOnly Day, Money Price, ImmutableArray<int> Ids,
                ImmutableList<Finding> Log, IReadOnlyList<Finding> Findings, Dictionary<string, int> Votes,
                HashSet<string> Tags, Guid Id, string? Note);

            public static class Routes
            {
                public static void Build(Graph<Call> g)
                {
                    g.Until(c => c.Status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable || (int)c.Status >= 500)
                     .Until(c => c.Code is >= 200 and < 300 && Enum.IsDefined(c.Status) && c.Status.ToString() == nameof(HttpStatusCode.OK))
                     .Until(c => c.Status switch { HttpStatusCode.NotFound or HttpStatusCode.Gone => true, _ => false })
                     .Until(c => c.ContentType == System.Net.Mime.MediaTypeNames.Application.Json && Path.GetExtension(c.FileName) is ".pdf" or ".docx")
                     .Until(c => Path.GetFileNameWithoutExtension(c.FileName).Length > 3 && Path.HasExtension(c.FileName) && !Path.IsPathRooted(c.FileName))
                     .Until(c => WebUtility.UrlDecode(c.Url).Contains("q=", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(c.Url, UriKind.Absolute, out var uri) && uri.Host.EndsWith(".org"))
                     .Until(c => c.Tier >= Tier.Pro && c.Perms.HasFlag(Perm.Write) && Enum.Parse<Tier>("Pro") == c.Tier && (c.Perms & Perm.Read) != 0)
                     .Until(c => string.IsNullOrWhiteSpace(c.Note) || c.Note.Trim().ToUpperInvariant().StartsWith("URGENT", StringComparison.Ordinal))
                     .Until(c => string.Equals(c.Url, "x", StringComparison.OrdinalIgnoreCase) && c.Url.Split('/', StringSplitOptions.RemoveEmptyEntries).Length > 2)
                     .Until(c => c.At.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || c.At.Date.AddDays(1) > c.Due.UtcDateTime)
                     .Until(c => c.Elapsed > TimeSpan.FromMinutes(5) && c.Day > DateOnly.FromDateTime(c.At) && DateTime.DaysInMonth(c.At.Year, c.At.Month) == 31)
                     .Until(c => DateTime.SpecifyKind(c.At, DateTimeKind.Utc) < c.Due.UtcDateTime && c.At.ToString("O", CultureInfo.InvariantCulture).Length > 10)
                     .Until(c => DateTime.ParseExact("2026-01-01", "yyyy-MM-dd", CultureInfo.InvariantCulture) < c.At && c.Id != Guid.Empty)
                     .Until(c => c.Price == new Money(1m, "USD") && c.Price with { Amount = 0m } != c.Price && c.Price.Amount > 0m)
                     .Until(c => (c.Ids.IsDefaultOrEmpty || c.Ids.Contains(3)) && c.Log.IsEmpty && c.Log.Add(new Finding(1m)).Count == 1)
                     .Until(c => c.Findings.Count > 0 && c.Findings[0] with { Score = 1m } == new Finding(1m) && c.Findings.Contains(new Finding(2m)))
                     .Until(c => c.Votes.Keys.Any(k => k.Length > 1) && c.Votes.Values.Sum() > 3 && c.Tags.Contains("vip") && c.Tags.Overlaps(["a"]))
                     .Until(c => c.Findings.DistinctBy(f => f.Source).Count() > 1 && c.Findings.ToHashSet().Count > 1 && c.Findings.MaxBy(f => f.Score)?.Source == "web")
                     .Until(c => { var (score, source) = c.Findings[0]; return score > 1m && source.Length > 0; })
                     .Until(c => c.Findings is [var first, ..] && first.Score > 1m && c.Findings.Select((f, i) => f.Score * i).Sum() > 3m)
                     .Until(c => string.Create(CultureInfo.InvariantCulture, $"{c.Code}:{c.At:yyyy}") == "200:2026")
                     .Until(c => DateTime.UtcNow > c.At);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void ConstantsNameofIoExceptionsAndThePureMembersOfSystemIoAndSystemNet_AreAllowed()
    {
        var diagnostics = Run("""
            public sealed record Doc(string Name, string Address, System.Net.Sockets.SocketError Error, FileAttributes Attributes);

            public static class Checks
            {
                public static bool Parse(string text)
                {
                    if (text.Length == 0) throw new InvalidDataException(nameof(File.Exists) + nameof(Environment.TickCount));
                    return IPAddress.TryParse(text, out var ip) && IPAddress.IsLoopback(ip) && Path.Combine("a", text).Length > Path.DirectorySeparatorChar;
                }
            }

            public static class Routes
            {
                public static void Build(Graph<Doc> g)
                {
                    g.Until(d => Checks.Parse(d.Address) && WebUtility.HtmlEncode(d.Name) != d.Name && Path.ChangeExtension(d.Name, ".txt").Length > 4)
                     .Until(d => d.Error is System.Net.Sockets.SocketError.TimedOut && d.Attributes.HasFlag(FileAttributes.Hidden))
                     .Until(d => new IOException(d.Name).Message.Length > 0 && Path.GetFileName(d.Name) != Path.GetDirectoryName(d.Name))
                     .Until(d => File.Exists(d.Name));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'File.Exists(d.Name)': The route reads I/O (File.Exists). A rerun would route differently. Do the I/O in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void FilesStreamsSocketsHttpAndThePathMembersThatReadTheMachine_AreStillReported()
    {
        var diagnostics = Run("""
            public sealed record Doc(string Name);

            public static class Routes
            {
                public static void Build(Graph<Doc> g)
                {
                    g.Until(d => File.ReadAllText(d.Name).Length > 0)
                     .Until(d => new FileInfo(d.Name).Length > 0)
                     .Until(d => new StreamReader(d.Name).ReadLine() == "x")
                     .Until(d => Directory.Exists(d.Name))
                     .Until(d => Stream.Null.CanRead)
                     .Until(d => Path.GetTempPath().Length > 0)
                     .Until(d => Path.GetFullPath(d.Name).Length > 0)
                     .Until(d => Path.GetRandomFileName().Length > 0)
                     .Until(d => Dns.GetHostName().Length > 0)
                     .Until(d => new System.Net.Http.HttpClient().Timeout > TimeSpan.Zero)
                     .Until(d => new System.Net.Sockets.TcpClient().Connected);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'File.ReadAllText(d.Name)': The route reads I/O (File.ReadAllText). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'new FileInfo(d.Name)': The route reads I/O (new FileInfo). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'new StreamReader(d.Name)': The route reads I/O (new StreamReader). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'Directory.Exists(d.Name)': The route reads I/O (Directory.Exists). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'Stream.Null': The route reads I/O (Stream.Null). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'Path.GetTempPath()': The route reads the environment (Path.GetTempPath). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'Path.GetFullPath(d.Name)': The route reads the environment (Path.GetFullPath). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'Path.GetRandomFileName()': The route reads a random source (Path.GetRandomFileName). A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'Dns.GetHostName()': The route reads I/O (Dns.GetHostName). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'new System.Net.Http.HttpClient()': The route reads I/O (new HttpClient). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'new System.Net.Sockets.TcpClient()': The route reads I/O (new TcpClient). A rerun would route differently. Do the I/O in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void StaticPropertiesOfCompiledTypesThatReadTheProcess_AreBW0028()
    {
        var diagnostics = Run("""
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g)
                {
                    g.Until(s => System.Diagnostics.Activity.Current is null)
                     .Until(s => AppContext.BaseDirectory.Length > s.Round)
                     .Until(s => CultureInfo.DefaultThreadCurrentCulture is null)
                     .Until(s => OperatingSystem.IsWindows())
                     .Until(s => System.Runtime.InteropServices.RuntimeInformation.OSDescription.Length > s.Round);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'System.Diagnostics.Activity.Current': The route reads the environment (Activity.Current). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'AppContext.BaseDirectory': The route reads the environment (AppContext.BaseDirectory). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'CultureInfo.DefaultThreadCurrentCulture': The route reads the environment (CultureInfo.DefaultThreadCurrentCulture). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'OperatingSystem.IsWindows()': The route reads the environment (OperatingSystem.IsWindows). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'System.Runtime.InteropServices.RuntimeInformation.OSDescription': The route reads the environment (RuntimeInformation.OSDescription). A rerun would route differently. Read the value in a node and store it in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void GuardClausesAndConstrainedComparisonsInAHelper_AreAllowed()
    {
        var diagnostics = Run("""
            public static class Guards
            {
                public static bool Valid(ResearchState s, string name)
                {
                    ArgumentNullException.ThrowIfNull(s);
                    ArgumentException.ThrowIfNullOrWhiteSpace(name);
                    ArgumentOutOfRangeException.ThrowIfNegative(s.Round);
                    return Max(s.Round, 3) == s.Round && Same(name, "x") && Older(s.LastFoundAt, s.Deadline);
                }

                public static T Max<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) >= 0 ? a : b;

                public static bool Same<T>(T a, T b) where T : IEquatable<T> => a.Equals(b);

                public static bool Older<T>(T a, T b) where T : IComparable => a.CompareTo(b) < 0;
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => Guards.Valid(s, "x")).Until(s => HashCode.Combine(s.Round, s.Status) > 0);
            }
            """);

        Assert.Equal(
            [
                "BW0028 'HashCode.Combine(s.Round, s.Status)': The route reads a hash seeded per process (HashCode.Combine). A rerun would route differently. Compare the values instead, or compute a stable key in a node and store it in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void ARouteMayChangeTheObjectsThatItMakes()
    {
        var diagnostics = Run("""
            public sealed record Basket(List<Finding> Items, int[] Counts, ImmutableArray<int> Ids, Tally Shared);

            public sealed class Tally
            {
                public int Total { get; private set; }
                public void Add(int n) => Total += n;
                public Tally With(int n) { Add(n); return this; }
            }

            public static class Keys
            {
                public static string Of(Basket b)
                {
                    var key = new StringBuilder();
                    key.Append(b.Items.Count).Append(':').AppendLine("x");
                    foreach (var item in b.Items) { key.Append(item.Source); }
                    key.Length = 0;
                    return key.ToString();
                }
            }

            public static class Routes
            {
                public static void Build(Graph<Basket> g)
                {
                    g.Until(b => Keys.Of(b).Length > 3)
                     .Until(b => { var seen = new HashSet<string>(); foreach (var f in b.Items) { if (!seen.Add(f.Source)) return true; } return false; })
                     .Until(b => { var seen = new HashSet<string>(); return b.Items.Where(f => seen.Add(f.Source)).Count() > 2; })
                     .Until(b => { var sorted = b.Items.ToList(); sorted.Sort((x, y) => x.Score.CompareTo(y.Score)); return sorted[0].Score > 1m; })
                     .Until(b => { var counts = new int[3]; counts[0] = b.Items.Count; Array.Sort(counts); return counts[2] > 1; })
                     .Until(b => { var best = (Score: 0m, Source: ""); foreach (var f in b.Items) { if (f.Score > best.Score) { best.Score = f.Score; } } return best.Score > 1m; })
                     .Until(b => { var builder = b.Ids.ToBuilder(); builder.Add(1); return builder.Count > 2; })
                     .Until(b => { var tally = new Tally(); tally.Add(b.Items.Count); return tally.With(1).Total > 2; })
                     .Until(b => { var watched = new ObservableCollection<int>(b.Ids); watched.Add(1); return watched.Count > 2; })
                     .Until(b => b.Shared.With(1).Total > 2)
                     .OnSignal<Finding>((b, f) => { var next = new List<Finding>(b.Items); next.Add(f); next.RemoveAll(x => x.Score < 0m); return b with { Items = next }; })
                     .OnSignal<int>((b, n) => { List<Finding> next = [.. b.Items]; next.Insert(0, new Finding(n)); return b with { Items = next }; })
                     .Until(b => { b.Items.Clear(); return true; });
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'b.Shared.With(1)' at 'Total += n': The route changes state (Tally.Total) through Tally.With > Tally.Add. Return a new value with 'with' in a node.",
                "BW0029 'b.Items.Clear()': The route changes state (List.Clear). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AWriteThroughALocalSpanOrRefThatReachesTheState_IsBW0029()
    {
        var diagnostics = Run("""
            public sealed record Basket(List<Finding> Items, int[] Counts, StringBuilder Log);

            public static class Routes
            {
                public static void Build(Graph<Basket> g)
                {
                    g.Until(b => { var items = b.Items; items.Add(new Finding(1m)); return true; })
                     .Until(b => { var items = new List<Finding>(); items = b.Items; items.Clear(); return true; })
                     .Until(b => b.Log.Append("x").Length > 0)
                     .Until(b => { var copy = b.Counts; copy[0] = 1; return true; })
                     .Until(b => { var view = new Span<int>(b.Counts); view[0] = 1; return true; })
                     .Until(b => { ref var first = ref b.Counts[0]; first = 5; return true; })
                     .Until(b => { b.Counts.AsSpan().Sort(); return true; })
                     .Until(b => { var source = new int[3]; source.CopyTo(b.Counts.AsSpan()); return true; })
                     .Until(b => { Array.Sort(b.Counts); return true; });
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'items.Add(new Finding(1m))': The route changes state (List.Add). Return a new value with 'with' in a node.",
                "BW0029 'items.Clear()': The route changes state (List.Clear). Return a new value with 'with' in a node.",
                "BW0029 'b.Log.Append(\"x\")': The route changes state (StringBuilder.Append). Return a new value with 'with' in a node.",
                "BW0029 'copy[0] = 1': The route changes state (an array element). Return a new value with 'with' in a node.",
                "BW0029 'view[0] = 1': The route changes state (Span.this). Return a new value with 'with' in a node.",
                "BW0029 'first = 5': The route changes state (first). Return a new value with 'with' in a node.",
                "BW0029 'b.Counts.AsSpan().Sort()': The route changes state (MemoryExtensions.Sort). Return a new value with 'with' in a node.",
                "BW0029 'source.CopyTo(b.Counts.AsSpan())': The route changes state (MemoryExtensions.CopyTo). Return a new value with 'with' in a node.",
                "BW0029 'Array.Sort(b.Counts)': The route changes state (Array.Sort). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AStaticReadonlyRecordOrCollectionOfRecords_IsAllowed_AndOneWithMutableStateIsBW0027()
    {
        var diagnostics = Run("""
            public sealed record Policy(int MaxRounds, TimeSpan Window, Status Floor);

            public record Tag(string Name);

            public readonly record struct Money(decimal Amount, string Currency);

            public sealed record Node(string Name, Node? Next);

            public sealed record Cache(List<string> Items);

            public sealed record Counter { public int Count { get; set; } }

            public sealed class Box { public int Value; }

            public static class Defaults
            {
                public static readonly Policy Standard = new(5, TimeSpan.FromHours(1), Status.Open);
                public static readonly ImmutableArray<Finding> Seed = [new Finding(1m)];
                public static readonly ImmutableList<Tag> Tags = ImmutableList.Create(new Tag("vip"));
                public static readonly Money Fee = new(1m, "USD");
                public static readonly Node Chain = new("a", new Node("b", null));
                public static readonly Cache Shared = new([]);
                public static readonly Counter Hits = new();
                public static readonly Box Boxed = new();
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g)
                {
                    g.Until(s => s.Round > Defaults.Standard.MaxRounds && s.Status >= Defaults.Standard.Floor)
                     .Until(s => s.Findings.Contains(Defaults.Seed[0]) && Defaults.Tags[0].Name == "vip")
                     .Until(s => Defaults.Fee.Amount > 0m && Defaults.Chain.Next?.Name == "b")
                     .Until(s => Defaults.Shared.Items.Count > s.Round)
                     .Until(s => Defaults.Hits.Count > s.Round)
                     .Until(s => Defaults.Boxed.Value > s.Round);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0027 'Defaults.Shared': The route captures 'Defaults.Shared'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 'Defaults.Hits': The route captures 'Defaults.Hits'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 'Defaults.Boxed': The route captures 'Defaults.Boxed'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AStaticReadonlyFieldOfACompiledTypeThatIsNotAKnownImmutableType_IsBW0027_InTheBuildAndInTheIde()
    {
        const string declared = """
            namespace Lib;

            public sealed class Counter
            {
                private int _n;
                public int Count => _n;
                public void Bump() => _n++;
            }

            public sealed record Limit(int Max);
            """;
        const string routes = """
            public static class Shared
            {
                public static readonly Lib.Counter Hits = new();
                public static readonly Lib.Limit Cap = new(3);
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => Shared.Hits.Count > s.Round).Until(s => Shared.Cap.Max > s.Round);
            }
            """;

        string[] expected =
        [
            "BW0027 'Shared.Hits': The route captures 'Shared.Hits'. A route can read only its state. Read it from a method marked [AgentPure] if its type is immutable, because the analyzer cannot see the private fields of a compiled type, or write the value into the state in a node.",
            "BW0027 'Shared.Cap': The route captures 'Shared.Cap'. A route can read only its state. Read it from a method marked [AgentPure] if its type is immutable, because the analyzer cannot see the private fields of a compiled type, or write the value into the state in a node.",
        ];
        Assert.Equal(expected, Run(routes, AnalyzerHarness.Library("CounterLibrary", declared)));
        Assert.Equal(expected, Run(routes, AnalyzerHarness.ProjectInTheIde("CounterProject", declared)));
    }

    [Fact]
    public void ACallWritesOnlyTheObjectItChanges_SoCopiesAndDestinationsIntoTheStateAreBW0029()
    {
        var diagnostics = Run("""
            public sealed record Bytes(int[] Ints, char[] Chars, char[] Buffer, byte[] Raw, ImmutableArray<int> Ids, string Name, int Round);

            public static class Routes
            {
                public static void Build(Graph<Bytes> g)
                {
                    g.Until(b => new StringBuilder().Append(b.Chars).Length > 0)
                     .Until(b => { var builder = ImmutableArray.CreateBuilder<int>(); builder.AddRange(b.Ints); return builder.Count > 0; })
                     .Until(b => { var mine = new int[b.Ints.Length]; b.Ints.CopyTo(mine, 0); return mine[0] > 0; })
                     .Until(b => { var buffer = new char[8]; return b.Round.TryFormat(buffer, out var written) && written > 0; })
                     .Until(b => { Span<char> buffer = stackalloc char[8]; return b.Round.TryFormat(buffer, out _) && b.Name.AsSpan().TryCopyTo(buffer); })
                     .Until(b => { var builder = ImmutableArray.CreateBuilder<int>(); builder.Add(b.Round); return builder.ToImmutable().Length > 0; })
                     .Until(b => { var mine = new int[3]; mine.CopyTo(b.Ints, 0); return true; })
                     .Until(b => { b.Ids.CopyTo(b.Ints); return true; })
                     .Until(b => b.Name.AsSpan().TryCopyTo(b.Buffer))
                     .Until(b => b.Round.TryFormat(b.Buffer, out _))
                     .Until(b => Encoding.UTF8.GetBytes(b.Name, 0, 1, b.Raw, 0) > 0);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'mine.CopyTo(b.Ints, 0)': The route changes state (Array.CopyTo). Return a new value with 'with' in a node.",
                "BW0029 'b.Ids.CopyTo(b.Ints)': The route changes state (ImmutableArray.CopyTo). Return a new value with 'with' in a node.",
                "BW0029 'b.Name.AsSpan().TryCopyTo(b.Buffer)': The route changes state (ReadOnlySpan.TryCopyTo). Return a new value with 'with' in a node.",
                "BW0029 'b.Round.TryFormat(b.Buffer, out _)': The route changes state (Int32.TryFormat). Return a new value with 'with' in a node.",
                "BW0031 'Encoding.UTF8.GetBytes(b.Name, 0, 1, b.Raw, 0)': The route calls 'Encoding.GetBytes', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    [Fact]
    public void AStaticReadonlyMemberThatAStaticConstructorReassigns_IsBW0027()
    {
        var diagnostics = Run("""
            public static class Limits
            {
                public static readonly TimeSpan Window = TimeSpan.Zero;
                public static int Max { get; } = 3;
                public static readonly int Floor = 1;

                static Limits()
                {
                    Window = TimeSpan.FromMinutes(DateTime.UtcNow.Minute);
                    Max = Environment.ProcessorCount;
                }
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => s.Deadline - s.LastFoundAt > Limits.Window).Until(s => s.Round > Limits.Max + Limits.Floor);
            }
            """);

        Assert.Equal(
            [
                "BW0027 'Limits.Window': The route captures 'Limits.Window'. A route can read only its state. Set it only in an initializer where it is declared, because the analyzer does not read a static constructor.",
                "BW0027 'Limits.Max': The route captures 'Limits.Max'. A route can read only its state. Set it only in an initializer where it is declared, because the analyzer does not read a static constructor.",
            ],
            diagnostics);
    }

    [Fact]
    public void AgentPure_IsTrustedOnTheCalledMember_OnEachOverride_AndOnAGetter()
    {
        var diagnostics = Run("""
            public interface IRule { bool Holds(ResearchState s); }
            public sealed class Marked : IRule { [AgentPure] public bool Holds(ResearchState s) => Environment.ProcessorCount > 0; }
            public sealed class Plain : IRule { public bool Holds(ResearchState s) => s.Round > 1; }

            public abstract class Gate
            {
                public abstract bool Open(ResearchState s);
                [AgentPure] public virtual bool Trusted(ResearchState s) => true;
            }
            public sealed class MarkedGate : Gate
            {
                [AgentPure] public override bool Open(ResearchState s) => Environment.ProcessorCount > 0;
                public override bool Trusted(ResearchState s) => Environment.ProcessorCount > 1;
            }
            public sealed class PlainGate : Gate { public override bool Open(ResearchState s) => DateTime.UtcNow.Hour > 3; }

            public sealed record Ready(bool Flag)
            {
                public bool Now { [AgentPure] get => Flag && Environment.ProcessorCount > 0; }
            }

            public sealed record Ctx(ResearchState State, IRule Rule, Gate Gate, Ready Ready);

            public static class Routes
            {
                public static void Build(Graph<Ctx> g)
                {
                    g.Until(c => c.Rule.Holds(c.State))
                     .Until(c => c.Gate.Open(c.State))
                     .Until(c => c.Gate.Trusted(c.State))
                     .Until(c => c.Ready.Now);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'c.Gate.Open(c.State)' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through PlainGate.Open. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void AMemberOfACompiledLibrary_IsTrustedOnlyThroughAMarkedMethodThatCallsIt()
    {
        var library = AnalyzerHarness.Library("PolicyLibrary", """
            namespace Lib;

            public interface IPolicy { bool Allows(int round); }

            public sealed record Limit(int Max);
            """);

        var diagnostics = Run(
            """
            public sealed class Local : Lib.IPolicy { [AgentPure] public bool Allows(int round) => round > 1; }

            public sealed record Ctx(Lib.IPolicy Policy, int Round);

            public static class Policies
            {
                private static readonly Lib.Limit Cap = new(3);

                [AgentPure] public static bool Allows(Lib.IPolicy policy, int round) => policy.Allows(round);
                [AgentPure] public static int CapMax() => Cap.Max;
            }

            public static class Routes
            {
                public static void Build(Graph<Ctx> g)
                {
                    g.Until(c => Policies.Allows(c.Policy, c.Round) && Policies.CapMax() > c.Round)
                     .Until(c => c.Policy.Allows(c.Round));
                }
            }
            """,
            library);

        Assert.Equal(
            [
                "BW0031 'c.Policy.Allows(c.Round)': The route calls 'IPolicy.Allows', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    [Fact]
    public void AWrapperMayCallItsOwnRouteParameters_ButNotAPlainOrReassignedDelegate()
    {
        var diagnostics = Run("""
            public static class Combinators
            {
                public static Graph<ResearchState> Either(
                    this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> a, [AgentRoute] Func<ResearchState, bool> b) =>
                    g.Until(s => a(s) || b.Invoke(s));

                public static Graph<ResearchState> Not(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done)
                {
                    return g.Until(Negated);

                    bool Negated(ResearchState s) => !done(s);
                }

                public static Graph<ResearchState> Plain(this Graph<ResearchState> g, Func<ResearchState, bool> done) =>
                    g.Until(s => done(s));

                public static Graph<ResearchState> Swapped(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done)
                {
                    done = s => DateTime.UtcNow > s.Deadline;
                    return g.Until(s => done(s));
                }
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Either(s => s.IsSufficient, s => s.Round > 3).Not(s => DateTime.UtcNow > s.Deadline);
            }
            """);

        Assert.Equal(
            [
                "BW0027 'done': The route captures 'done'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0027 'done': The route captures 'done'. A route can read only its state. Write the value into the state in a node, then read it here.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void ARouteOnABuilderInACompiledLibrary_IsChecked_AsF13WillShipIt()
    {
        var library = AnalyzerHarness.Library("FlowLibrary", """
            using System;
            using BackWave.Pro.Agents;

            namespace Lib
            {
                public sealed class Flow<T>
                {
                    public Flow<T> Until([AgentRoute] Func<T, bool> done) => this;
                }
            }

            namespace Demo
            {
                public static class FlowExtensions
                {
                    public static Lib.Flow<T> Unless<T>(this Lib.Flow<T> flow, [AgentRoute] Func<T, bool> stop) => flow;
                }
            }
            """);

        var diagnostics = Run(
            """
            public static class Routes
            {
                public static void Build(Lib.Flow<ResearchState> f) =>
                    f.Until(s => s.Round > 1).Until(s => DateTime.UtcNow > s.Deadline)
                     .Unless(s => s.IsSufficient).Unless(s => DateTime.UtcNow > s.Deadline);
            }
            """,
            library);

        Assert.Equal(
            [
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void ARouteOnAConstructorAnInterfaceANamedArgumentOrNull_IsChecked()
    {
        var diagnostics = Run("""
            public interface IFlow<T> { IFlow<T> Until([AgentRoute] Func<T, bool> done); }

            public sealed class Step<T> { public Step([AgentRoute] Func<T, bool> guard, string name = "") { } }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g, IFlow<ResearchState> flow)
                {
                    _ = new Step<ResearchState>(s => s.Round > 1);
                    _ = new Step<ResearchState>(s => DateTime.UtcNow > s.Deadline);
                    flow.Until(s => s.Round > 1).Until(s => DateTime.UtcNow > s.Deadline);
                    g.Until(done: s => s.Round > 1).When(condition: s => DateTime.UtcNow > s.Deadline);
                    g.Until(null!);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

    [Fact]
    public void AnObjectThatTheRouteMakes_MayBeChangedByTheMethodsAndHelpersThatItIsPassedTo()
    {
        var diagnostics = Run("""
            public sealed record Bag(List<string> Names, List<Finding> Findings, int Round, HashSet<string> Seen);

            public sealed class Counts
            {
                private readonly Dictionary<string, int> counts = new();
                public void Add(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;
                public int Max => counts.Count == 0 ? 0 : counts.Values.Max();
            }

            public sealed class Tally
            {
                public Tally(int start) { Total = start; }
                public int Total { get; private set; }
                public void Add(int n) => Total += n;
            }

            public sealed class Wrap
            {
                private readonly List<Finding> items;
                public Wrap(List<Finding> items) { this.items = items; }
                public void Push(Finding f) => items.Add(f);
            }

            public static class Collect
            {
                public static void Sources(Bag b, List<string> into) { foreach (var f in b.Findings) { into.Add(f.Source); } }
                public static void FillFrom(this List<string> into, Bag b) => into.AddRange(b.Findings.Select(f => f.Source));
                public static void Swap(List<string> into, Bag b) { into = b.Names; into.Add("x"); }
            }

            public static class Routes
            {
                public static void Build(Graph<Bag> g)
                {
                    g.Until(b => { var c = new Counts(); foreach (var f in b.Findings) { c.Add(f.Source); } return c.Max > 2; })
                     .Until(b => { var t = new Tally(b.Round); t.Add(1); return t.Total > 2; })
                     .Until(b => { var names = new List<string>(); Collect.Sources(b, names); names.FillFrom(b); return names.Count > 2; })
                     .Until(b => { var seen = new HashSet<string>(); return b.Findings.Select(f => f.Source).All(seen.Add); })
                     .Until(b => { var w = new Wrap(b.Findings); w.Push(new Finding(1m)); return true; })
                     .Until(b => { b.Names.FillFrom(b); return true; })
                     .Until(b => { Collect.Swap(new List<string>(), b); return true; })
                     .Until(b => b.Findings.Select(f => f.Source).All(b.Seen.Add));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'w.Push(new Finding(1m))' at 'items.Add(f)': The route changes state (List.Add) through Wrap.Push. Return a new value with 'with' in a node.",
                "BW0029 'b.Names.FillFrom(b)' at 'into.AddRange(b.Findings.Select(f => f.Source))': The route changes state (List.AddRange) through Collect.FillFrom. Return a new value with 'with' in a node.",
                "BW0029 'Collect.Swap(new List<string>(), b)' at 'into.Add(\"x\")': The route changes state (List.Add) through Collect.Swap. Return a new value with 'with' in a node.",
                "BW0029 'b.Seen.Add': The route changes state (HashSet.Add). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AgentPure_IsTrustedBeforeTheTables_ThroughAnOverrideOrImplementation_AndOnAStaticAutoPropertyGetter()
    {
        var diagnostics = Run("""
            public abstract class Rule { [AgentPure] public abstract bool Done(ResearchState s); }
            public sealed class MaxRounds : Rule { public override bool Done(ResearchState s) => Environment.ProcessorCount > s.Round; }

            public interface ICheck { [AgentPure] bool Holds(ResearchState s); }
            public sealed class Impl : ICheck { public bool Holds(ResearchState s) => Environment.ProcessorCount > 0; }

            public sealed class Plain { public bool Holds(ResearchState s) => Environment.ProcessorCount > 0; }

            public readonly record struct OrderId(int Value) { [AgentPure] public override int GetHashCode() => Value; }

            public static class Known { public static IReadOnlyList<string> Names { [AgentPure] get; } = new[] { "a" }; }

            public sealed class Frozen : TimeProvider { public DateTimeOffset Fixed { [AgentPure] get => DateTimeOffset.UnixEpoch; } }

            public interface IMarked { [AgentPure] bool Holds(ResearchState s); }
            public class Base : IMarked { public virtual bool Holds(ResearchState s) => s.Round > 0; }
            public sealed class Derived : Base { public override bool Holds(ResearchState s) => Environment.ProcessorCount > 0; }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g, Graph<Frozen> clocks)
                {
                    clocks.Until(c => c.Fixed > DateTimeOffset.MinValue);
                    g.Until(s => new MaxRounds().Done(s))
                     .Until(s => new Impl().Holds(s))
                     .Until(s => new OrderId(s.Round).GetHashCode() % 2 == 0)
                     .Until(s => Known.Names.Contains(s.Findings[0].Source))
                     .Until(s => new Derived().Holds(s))
                     .Until(s => new Plain().Holds(s));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'new Plain().Holds(s)' at 'Environment.ProcessorCount': The route reads the environment (Environment.ProcessorCount) through Plain.Holds. A rerun would route differently. Read the value in a node and store it in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void AStaticAbstractOrPartialProperty_IsNotAStaticAutoProperty()
    {
        var diagnostics = Run("""
            public interface IThreshold { static abstract int Max { get; } }
            public sealed class Five : IThreshold { public static int Max => 5; }

            public static partial class Lim { public static partial int Max { get; } }
            public static partial class Lim { public static partial int Max { get => 3; } }

            public static class Mutable { public static int Count { get; set; } }

            public static class Gates { public static bool Over<T>(ResearchState s) where T : IThreshold => s.Round > T.Max; }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => Gates.Over<Five>(s)).Until(s => s.Round > Lim.Max).Until(s => s.Round > Mutable.Count);
            }
            """);

        Assert.Equal(["BW0027 'Mutable.Count': The route captures 'Mutable.Count'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node."], diagnostics);
    }

    [Fact]
    public void StructCopiesViewsEnumeratorsSwitchSectionsAndReadOnlyShells_AreAllowed_AndAWriteIntoTheStateIsBW0029()
    {
        var diagnostics = Run("""
            public struct Pos { public int X; public int Y { get; set; } }

            public sealed class Box { private Pos p; public Box() { p.X = 1; } public int X => p.X; }

            public sealed record Shape(Pos P, SortedSet<int> Ranks, int[] Arr, char[] Chars, List<Finding> Items);

            public static class Bounds
            {
                public static readonly (int Min, int Max) Pair = (1, 5);
                public static readonly int? Limit = 3;
                public static readonly KeyValuePair<string, int> Entry = new("a", 1);
                public static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
                public static readonly Pos Origin = new();
            }

            public static class Routes
            {
                public static void Build(Graph<Shape> g)
                {
                    g.Until(s => new Box().X > 0)
                     .Until(s => { var p = s.P; p.Y = 3; p.X = 2; return p.Y > s.P.Y; })
                     .Until(s => s.Ranks.Reverse().First() > 0)
                     .Until(s => ImmutableArray.Create(s.Arr.AsSpan(0, 1)).Length > 0)
                     .Until(s => { var e = s.Items.GetEnumerator(); return e.MoveNext() && e.Current.Score > 1m; })
                     .Until(s => { switch (s.Arr.Length) { case 0: var seen = new HashSet<int>(); seen.Add(1); return seen.Count > 0; default: return false; } })
                     .Until(s => { var a = new int[3]; var view = a.AsSpan(); view[0] = 1; view.Sort(); return a[0] > 0; })
                     .Until(s => Bounds.Pair.Min < s.Arr.Length && Bounds.Limit > 0 && Bounds.Entry.Value > 0 && Bounds.Names.Equals("a", "A") && Bounds.Origin.X == 0)
                     .Until(s => Convert.TryToBase64Chars(new byte[] { 1 }, new char[8], out var n) && n > 0)
                     .Until(s => { s.Items.Reverse(); return true; })
                     .Until(s => Convert.ToBase64CharArray(new byte[] { 1 }, 0, 1, s.Chars, 0) > 0);
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 's.Items.Reverse()': The route changes state (List.Reverse). Return a new value with 'with' in a node.",
                "BW0029 'Convert.ToBase64CharArray(new byte[] { 1 }, 0, 1, s.Chars, 0)': The route changes state (Convert.ToBase64CharArray). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AnIncrementOrDeconstructionInAStaticConstructorOrOfARouteParameter_IsAWrite()
    {
        var diagnostics = Run("""
            public static class Counters
            {
                public static readonly int Bumped = 1;
                public static readonly int Split = 2;
                static Counters() { Bumped++; (Split, _) = (3, 4); }
            }

            public static class Routes
            {
                public static Graph<ResearchState> Late(this Graph<ResearchState> g, [AgentRoute] Func<ResearchState, bool> done)
                {
                    (done, var unused) = (s => DateTime.UtcNow > s.Deadline, 1);
                    return g.Until(done);
                }

                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => s.Round > Counters.Bumped).Until(s => s.Round > Counters.Split);
            }
            """);

        Assert.Equal(
            [
                "BW0031 'done': The route calls 'done', which is a delegate value the analyzer cannot read. Pass a lambda or a method group.",
                "BW0027 'Counters.Bumped': The route captures 'Counters.Bumped'. A route can read only its state. Set it only in an initializer where it is declared, because the analyzer does not read a static constructor.",
                "BW0027 'Counters.Split': The route captures 'Counters.Split'. A route can read only its state. Set it only in an initializer where it is declared, because the analyzer does not read a static constructor.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheEmptyCollectionOfAnyElementType_StructMembers_HttpMethod_BitOperations_Lookups_DebugAssert_ForEach_AndStringReader_AreAllowed()
    {
        var library = AnalyzerHarness.Library("TicketLibrary", """
            namespace Lib;

            public sealed record Ticket(string Id);
            """);

        var diagnostics = Run(
            """
            public sealed class Note { public string Text { get; set; } = ""; }

            public readonly struct Point { public Point(int x) { X = x; } public int X { get; } }

            public sealed record Queue(
                ImmutableArray<Lib.Ticket> Open, ImmutableList<Note> Notes, Point Here, Point Goal,
                System.Net.Http.HttpMethod Method, List<Finding> Findings, uint Bits, string Csv);

            public static class None { public static ImmutableArray<T> Of<T>() => ImmutableArray<T>.Empty; }

            public static class Checks
            {
                public static bool Positive(int n) { System.Diagnostics.Debug.Assert(n >= 0); return n > 0; }
            }

            public static class Shared { public static readonly ImmutableList<Note> Notes = ImmutableList.Create(new Note()); }

            public static class Routes
            {
                public static void Build(Graph<Queue> g)
                {
                    g.Until(q => q.Open == ImmutableArray<Lib.Ticket>.Empty && None.Of<int>().Length == q.Open.Length)
                     .OnSignal<int>((q, n) => q with { Notes = ImmutableList<Note>.Empty })
                     .Until(q => q.Here.Equals(q.Goal) || q.Here.ToString() == "x")
                     .Until(q => q.Method == System.Net.Http.HttpMethod.Get || q.Method.Equals(System.Net.Http.HttpMethod.Post))
                     .Until(q => System.Numerics.BitOperations.PopCount(q.Bits) > 2)
                     .Until(q => q.Findings.ToLookup(f => f.Source).Contains("web") && q.Findings.ToLookup(f => f.Source)["web"].Count() > 1)
                     .Until(q => Checks.Positive(q.Findings.Count))
                     .Until(q => { var total = 0m; q.Findings.ForEach(f => total += f.Score); return total > 1m; })
                     .Until(q => new StringReader(q.Csv).ReadLine() == "x")
                     .Until(q => { q.Findings.ForEach(f => q.Findings.Remove(f)); return true; })
                     .Until(q => Shared.Notes.Count > 0);
                }
            }
            """,
            library);

        Assert.Equal(
            [
                "BW0029 'q.Findings.Remove(f)': The route changes state (List.Remove). Return a new value with 'with' in a node.",
                "BW0027 'Shared.Notes': The route captures 'Shared.Notes'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheDocumentedSourcesOfChangeBlockingAndPureApis_GiveTheirDiagnostics()
    {
        var diagnostics = Run("""
            public sealed record Clocked(int Round, System.Text.Json.JsonElement Doc, byte[] Raw, DateTime At, TimeProvider Time);

            public readonly record struct Money(decimal Amount)
            {
                public static Money operator +(Money a, Money b) => new(a.Amount + b.Amount + DateTime.UtcNow.Second);
            }

            public static class Lists { public static readonly System.Collections.Frozen.FrozenSet<string> Known = System.Collections.Frozen.FrozenSet.ToFrozenSet(new[] { "a" }); }

            public static class Routes
            {
                public static void Build(Graph<Clocked> g)
                {
                    g.Until(c => c.Doc.GetProperty("ok").GetBoolean() && Encoding.UTF8.GetString(c.Raw).Length > 0)
                     .Until(c => ISOWeek.GetWeekOfYear(c.At) > 3 && Lists.Known.Contains("a"))
                     .Until(c => c.Time.GetUtcNow() > c.At)
                     .Until(c => Console.KeyAvailable)
                     .Until(c => TimeZoneInfo.Local.BaseUtcOffset > TimeSpan.Zero)
                     .Until(c => CultureInfo.CurrentCulture.Name == "en")
                     .Until(c => (new Money(1m) + new Money(2m)).Amount > 0m)
                     .Until(c => Monitor.IsEntered(c))
                     .Until(c => new SemaphoreSlim(1).Wait(0));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0028 'c.Time.GetUtcNow()': The route reads the clock (TimeProvider.GetUtcNow). A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'c.At': The route reads the environment (DateTimeOffset.implicit operator DateTimeOffset). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'Console.KeyAvailable': The route reads I/O (Console.KeyAvailable). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0028 'TimeZoneInfo.Local': The route reads the environment (TimeZoneInfo.Local). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'CultureInfo.CurrentCulture': The route reads the environment (CultureInfo.CurrentCulture). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'new Money(1m) + new Money(2m)' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through Money.operator +. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0030 'Monitor.IsEntered(c)': The route blocks (Monitor.IsEntered). A route must return at once. Await the work in a node and store the result in the state.",
                "BW0030 'new SemaphoreSlim(1)': The route blocks (new SemaphoreSlim). A route must return at once. Await the work in a node and store the result in the state.",
            ],
            diagnostics);
    }

    [Fact]
    public void ANewObject_StaysOwnedThroughALocalFunctionAnExtensionMethodGroupAGetOnlyPropertyACollectionInitializerAStructCopyAndANullCheck()
    {
        var diagnostics = Run("""
            public sealed class Histogram
            {
                public Dictionary<string, int> Counts { get; } = new();
                public void Add(string key) => Counts[key] = Counts.GetValueOrDefault(key) + 1;
            }

            public sealed class Bag { public List<string> Items { get; } = []; }

            public sealed class Given
            {
                public Given(List<Finding> items) { Items = items; }
                public List<Finding> Items { get; } = [];
            }

            public class Holder { public virtual List<Finding> Items { get; } = []; }

            public sealed class Swapped(List<Finding> items) : Holder { public override List<Finding> Items => items; }

            public struct Counter
            {
                public Counter(int n) { N = n; }
                public int N;
                public void Bump() => N++;
            }

            public sealed class Tally : IEnumerable<int>
            {
                public int Total;
                public void Add(int n) => Total += n;
                public IEnumerator<int> GetEnumerator() { yield return Total; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }

            public sealed class Shared : IEnumerable<int>
            {
                public static readonly List<int> All = [];
                public void Add(int n) => All.Add(n);
                public IEnumerator<int> GetEnumerator() => All.GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }

            public sealed class Box
            {
                public Counter C;
                public HashSet<string> Seen { get; } = [];
                public List<Finding> Findings { get; } = [];
            }

            public static class Sets
            {
                public static bool AddTo(this HashSet<string> set, string item) => set.Add(item);
                public static bool Bumped(Counter c) { c.Bump(); return c.N > 0; }
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g, Graph<Box> boxes)
                {
                    g.Until(s =>
                     {
                         var acc = new List<int>();
                         Fill(acc);
                         return acc.Count > 2;
                         void Fill(List<int> a) { foreach (var f in s.Findings) { a.Add(f.Source.Length); } }
                     })
                     .Until(s => { var seen = new HashSet<string>(); return s.Findings.Select(f => f.Source).All(seen.AddTo); })
                     .Until(s => { var h = new Histogram(); foreach (var f in s.Findings) { h.Add(f.Source); } return h.Counts.Count > 2; })
                     .Until(s => { var bag = new Bag(); bag.Items.Add(s.Findings[0].Source); return bag.Items.Count > 1; })
                     .Until(s => { List<int>? l = new(); l?.Add(s.Round); return l?.Count > 1; })
                     .Until(s => new Tally { s.Round, 2 }.Total > 3)
                     .Until(s => { var c = new Counter(s.Round); c.Bump(); return c.N > 2; })
                     .Until(s => { Counter c = default; c.Bump(); return c.N > s.Round; })
                     .Until(s => { Push(s.Findings); return true; void Push(List<Finding> a) => a.Add(new(1m)); })
                     .Until(s => { var given = new Given(s.Findings); given.Items.Clear(); return given.Items.Count == 0; })
                     .Until(s => { Holder h = new Swapped(s.Findings); h.Items.Clear(); return true; })
                     .Until(s => new Shared { s.Round }.Any());

                    boxes.Until(b => Sets.Bumped(b.C))
                         .Until(b => b.Findings.Select(f => f.Source).All(b.Seen.AddTo))
                         .Until(b => { b.C.Bump(); return b.C.N > 1; });
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 'Push(s.Findings)' at 'a.Add(new(1m))': The route changes state (List.Add) through Push. Return a new value with 'with' in a node.",
                "BW0029 'given.Items.Clear()': The route changes state (List.Clear). Return a new value with 'with' in a node.",
                "BW0029 'h.Items.Clear()': The route changes state (List.Clear). Return a new value with 'with' in a node.",
                "BW0027 's.Round' at 'All': The route captures 'Shared.All' through Shared.Add. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0029 'b.Seen.AddTo' at 'set.Add(item)': The route changes state (HashSet.Add) through Sets.AddTo. Return a new value with 'with' in a node.",
                "BW0029 'b.C.Bump()' at 'N++': The route changes state (Counter.N) through Counter.Bump. Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AFieldOrPropertyWhoseInitializerReadsItself_IsNotANewObject()
    {
        var diagnostics = Run("""
            public sealed class Loop
            {
                public readonly List<int> Items = new Loop().Items;
                public List<int> Names { get; } = new Loop().Names;
            }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => { var l = new Loop(); l.Items.Add(s.Round); l.Names.Add(1); return true; });
            }
            """);

        Assert.Equal(
            [
                "BW0029 'l.Items.Add(s.Round)': The route changes state (List.Add). Return a new value with 'with' in a node.",
                "BW0029 'l.Names.Add(1)': The route changes state (List.Add). Return a new value with 'with' in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void ASuppressedError_DoesNotHideTheErrorsOfTheExpressionAroundIt()
    {
        var diagnostics = Run("""
            public static class Routes
            {
                public static void Build(Graph<ResearchState> g)
                {
            #pragma warning disable BW0031
                    g.Until(s => s.Findings.Remove(new Finding(System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source).Length)))
                     .Until(s => new HashSet<string>().Add(System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source)));
            #pragma warning restore BW0031
                    g.Until(s => s.Findings.Remove(new Finding(System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source).Length)));
                }
            }
            """);

        Assert.Equal(
            [
                "BW0029 's.Findings.Remove(new Finding(System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source).Length))': The route changes state (List.Remove). Return a new value with 'with' in a node.",
                "BW0029 's.Findings.Remove(new Finding(System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source).Length))': The route changes state (List.Remove). Return a new value with 'with' in a node.",
                "BW0031 'System.Text.RegularExpressions.Regex.Escape(s.Findings[0].Source)': The route calls 'Regex.Escape', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheBaseConstructorAndInheritedInitializers_OfAnImplicitOrPrimaryConstructor_AreChecked()
    {
        var diagnostics = Run("""
            public abstract record Effect { public Guid Key { get; init; } = Guid.NewGuid(); }
            public sealed record SendEmail : Effect { public required string To { get; init; } }
            public record Step(string Name) { public DateTime At { get; } = DateTime.UtcNow; }
            public sealed record Approve(string Name) : Step(Name);
            public class Clocked { public Clocked() { Seen = DateTime.UtcNow; } public DateTime Seen; }
            public sealed class Plain : Clocked { }
            public sealed class Primary(int n) : Clocked { public int N = n; }
            public abstract record Quiet { public int Id { get; init; } = 1; }
            public sealed record Hush : Quiet;
            public sealed record Named(string Name) : Quiet;

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => new SendEmail { To = s.Findings[0].Source }.To.Length > 0)
                     .Until(s => new Approve(s.Findings[0].Source).Name == "a")
                     .Until(s => new Plain().Seen > s.Deadline)
                     .Until(s => new Primary(s.Round).N > 1)
                     .Until(s => new Hush().Id == s.Round && new Named("a").Id == 1);
            }
            """);

        Assert.Equal(
            [
                "BW0028 'new SendEmail { To = s.Findings[0].Source }' at 'Guid.NewGuid()': The route reads a random source (Guid.NewGuid) through new SendEmail > new Effect. A rerun would route differently. Draw the value in a node and store it in the state.",
                "BW0028 'new Approve(s.Findings[0].Source)' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through new Approve > new Step. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'new Plain()' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through new Plain > new Clocked. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0028 'new Primary(s.Round)' at 'DateTime.UtcNow': The route reads the clock (DateTime.UtcNow) through new Primary > new Clocked. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
            ],
            diagnostics);
    }

#if NET10_0_OR_GREATER
    [Fact]
    public void EnumerableShuffle_IsARandomSource()
    {
        var diagnostics = Run("""
            public sealed record Sample(int[] Arr);

            public static class Routes
            {
                public static void Build(Graph<Sample> g) => g.Until(x => x.Arr.Shuffle().First() > 1);
            }
            """);

        Assert.Equal(
            ["BW0028 'x.Arr.Shuffle()': The route reads a random source (Enumerable.Shuffle). A rerun would route differently. Draw the value in a node and store it in the state."],
            diagnostics);
    }
#endif

    [Fact]
    public void SeededHashesAReadIntoTheStateAndTheLocalTimeZone_AreReported_AndPureFormattingTypeTestsClonesAndComparers_AreAllowed()
    {
        var diagnostics = Run("""
            public sealed record Sample(int? Maybe, Int128 Big, char[] Buffer, int[] Arr, DateTime At, object Current);

            public static class Names
            {
                public static readonly IEqualityComparer<string> Comparer = StringComparer.OrdinalIgnoreCase;
                public static IReadOnlyList<int> Ids { get; } = ImmutableArray.Create(1, 2);
                public static readonly IList<int> Open = new List<int> { 1 };
            }

            public static class Routes
            {
                public static void Build(Graph<Sample> g) =>
                    g.Until(x => x.Big.GetHashCode() > 0)
                     .Until(x => (1..3).GetHashCode() > 0)
                     .Until(x => new StringReader("ab").Read(x.Buffer, 0, 2) > 0)
                     .Until(x => new DateTimeOffset(x.At).Offset == TimeSpan.Zero)
                     .Until(x => { DateTimeOffset local = x.At; return local.Year > 2000; })
                     .Until(x => Names.Open.Count > 0)
                     .Until(x => x.Maybe.GetHashCode() > 0 && x.Maybe.Equals(3))
                     .Until(x => FormattableString.Invariant($"{x.Big:D2}") == "01")
                     .Until(x => x.Current.GetType() == typeof(string) || x.Current.GetType() != typeof(int))
                     .Until(x => { var copy = (int[])x.Arr.Clone(); Array.Sort(copy); return copy[0] > 1; })
                     .Until(x => Names.Comparer.Equals("a", "A") && Names.Ids.Count > 1)
                     .Until(x => { var buffer = new char[2]; return new StringReader("ab").Read(buffer, 0, 2) > 0; });
            }
            """);

        Assert.Equal(
            [
                "BW0028 'x.Big.GetHashCode()': The route reads a hash seeded per process (Int128.GetHashCode). A rerun would route differently. Compare the values instead, or compute a stable key in a node and store it in the state.",
                "BW0028 '(1..3).GetHashCode()': The route reads a hash seeded per process (Range.GetHashCode). A rerun would route differently. Compare the values instead, or compute a stable key in a node and store it in the state.",
                "BW0029 'new StringReader(\"ab\").Read(x.Buffer, 0, 2)': The route changes state (StringReader.Read). Return a new value with 'with' in a node.",
                "BW0028 'new DateTimeOffset(x.At)': The route reads the environment (new DateTimeOffset). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'x.At': The route reads the environment (DateTimeOffset.implicit operator DateTimeOffset). A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0027 'Names.Open': The route captures 'Names.Open'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
            ],
            diagnostics);
    }

    [Fact]
    public void AnInstanceMethodThatARouteCalls_IsACaptureOfThis_WithAFixThatNamesStatic()
    {
        var diagnostics = Run("""
            public sealed class Agent
            {
                private readonly int limit = 3;

                private bool IsDone(ResearchState s) => s.Round > 3;

                public void Build(Graph<ResearchState> g) =>
                    g.Until(s => IsDone(s)).Until(s => s.Round > limit);
            }
            """);

        Assert.Equal(
            [
                "BW0027 'IsDone': The route captures 'this'. A route can read only its state. Make the method static if it does not read the instance, or write the value into the state in a node, then read it here.",
                "BW0027 'limit': The route captures 'this'. A route can read only its state. Write the value into the state in a node, then read it here.",
            ],
            diagnostics);
    }

    [Fact]
    public void TheDocumentedOwnershipAndTrustRules_HoldForSplitAndToArrayResultsAMarkedOverrideStringReaderAndEncodingBuffers()
    {
        var diagnostics = Run("""
            public class Check { public virtual bool Ok(ResearchState s) => true; }
            public class Marked : Check { [AgentPure] public override bool Ok(ResearchState s) => Environment.ProcessorCount > 0; }
            public sealed class Deeper : Marked { public override bool Ok(ResearchState s) => Environment.ProcessorCount > 1; }
            public sealed class Unmarked : Check { public override bool Ok(ResearchState s) => Environment.ProcessorCount > 2; }

            public static class Routes
            {
                public static void Build(Graph<ResearchState> g) =>
                    g.Until(s => { var parts = s.Findings[0].Source.Split(','); parts[0] = "x"; return parts.Length > 1; })
                     .Until(s => { var copy = s.Findings.ToArray(); copy[0] = new(1m); return copy.Length > 1; })
                     .Until(s => new Deeper().Ok(s) && new Marked().Ok(s))
                     .Until(s => new Unmarked().Ok(s))
                     .Until(s => { var r = new StringReader(s.Findings[0].Source); return r.Peek() > 0 && r.Read() > 0 && r.ReadToEnd().Length > 0; })
                     .Until(s => new StringReader("ab").ReadBlock(new char[2], 0, 2) > 0)
                     .Until(s => Encoding.UTF8.GetChars(new byte[2], 0, 2, new char[2], 0) > 0);
            }
            """);

        Assert.Equal(
            [
                "BW0028 'new Unmarked().Ok(s)' at 'Environment.ProcessorCount': The route reads the environment (Environment.ProcessorCount) through Unmarked.Ok. A rerun would route differently. Read the value in a node and store it in the state.",
                "BW0028 'new StringReader(\"ab\").ReadBlock(new char[2], 0, 2)': The route reads I/O (TextReader.ReadBlock). A rerun would route differently. Do the I/O in a node and store the result in the state.",
                "BW0031 'Encoding.UTF8.GetChars(new byte[2], 0, 2, new char[2], 0)': The route calls 'Encoding.GetChars', which has no source in this compilation and is not a known pure API. Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure.",
            ],
            diagnostics);
    }

    private static string[] Run(string source, params MetadataReference[] references) =>
        AnalyzerHarness.Run(new RoutePurityAnalyzer(), [Prelude + source], references)
            .Select(Describe)
            .ToArray();

    private static string Describe(Diagnostic diagnostic)
    {
        if (diagnostic.Location.SourceTree is null)
        {
            return diagnostic.ToString();
        }
        var span = diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
        var origin = diagnostic.AdditionalLocations.Count == 0
            ? ""
            : $" at '{diagnostic.AdditionalLocations[0].SourceTree!.ToString().Substring(diagnostic.AdditionalLocations[0].SourceSpan.Start, diagnostic.AdditionalLocations[0].SourceSpan.Length)}'";
        return $"{diagnostic.Id} '{span}'{origin}: {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
