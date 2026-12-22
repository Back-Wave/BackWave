using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace BackWave.SourceGenerators.Tests;

public sealed class RoutePurityVerifierTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Globalization;
        using System.Linq;
        using System.Net;
        using System.Threading.Tasks;
        using BackWave.Pro.Agents;

        namespace Demo;

        public sealed record Finding(decimal Score, string Source = "web");

        public sealed record S(
            int Round, List<Finding> Findings, ImmutableArray<int> Ids, ImmutableList<Finding> Log, int[] Arr,
            string Name, HttpStatusCode Status, string ContentType, Dictionary<string, int> Votes, DateTime Deadline);

        public sealed class Graph<TState>
        {
            public Graph<TState> Until([AgentRoute] Func<TState, bool> done) => this;
            public Graph<TState> Fold([AgentRoute] Func<TState, TState> fold) => this;
        }

        public static class Captured { public static int Value; }

        """;

    [Fact]
    public void AConstantOrEnumMemberOfSystemNet_IsNotIo()
    {
        var diagnostics = Run("""
            g.Until(s => s.Status == HttpStatusCode.TooManyRequests)
             .Until(s => s.Status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
             .Until(s => s.ContentType == System.Net.Mime.MediaTypeNames.Application.Pdf);
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void PathStringFunctions_AreNotIo()
    {
        var diagnostics = Run("""g.Until(s => System.IO.Path.GetExtension(s.Name) == ".pdf");""");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void TheEmptyFieldOfAnImmutableCollection_IsAllowed()
    {
        var diagnostics = Run("""
            g.Until(s => s.Ids == ImmutableArray<int>.Empty)
             .Until(s => ImmutableHashSet<string>.Empty.Contains(s.Name))
             .Fold(s => s with { Log = ImmutableList<Finding>.Empty });
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void AgentPureOnAnOverride_IsTrustedWhenTheCallDispatches()
    {
        var diagnostics = Run(
            "g.Until(s => Shapes.Pick(s).Ready());",
            """
            public abstract class Shape { public virtual bool Ready() => true; }
            public sealed class Calm : Shape { public override bool Ready() => true; }
            public sealed class Wild : Shape { [AgentPure] public override bool Ready() => Environment.ProcessorCount > 0; }
            public static class Shapes { public static Shape Pick(S s) => s.Round > 1 ? new Calm() : new Wild(); }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void AWrapperThatCombinesItsOwnRouteParameter_IsNotACapture()
    {
        var diagnostics = Run(
            "g.Both(s => s.Round > 1);",
            """
            public static class Combinators
            {
                public static Graph<S> Both(this Graph<S> g, [AgentRoute] Func<S, bool> done) => g.Until(s => done(s) && s.Round < 9);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void CommonPureIdioms_GiveNoDiagnostic()
    {
        var diagnostics = Run("""
            g.Until(s => s.Votes.GetValueOrDefault("yes") > 2
                && s.Findings.GroupBy(f => f.Source).Any(x => x.Count() > 1)
                && s.Findings.OrderBy(f => f.Score).ThenBy(f => f.Source).First().Score > 0m
                && (from f in s.Findings let big = f.Score > 1m where big select f).Any()
                && Math.Clamp(s.Round, 0, 10) > 2 && char.IsDigit(s.Name[0])
                && int.Parse(s.Name, CultureInfo.InvariantCulture) > 3
                && s.Round.ToString("D2", CultureInfo.InvariantCulture).Length == 2
                && decimal.Round(s.Findings[0].Score, 2) > 0m && s.Name.Split(',').Length > 1
                && StringComparer.OrdinalIgnoreCase.Equals(s.Name, "x") && s.Name.AsSpan().Trim().Length > 0
                && Array.IndexOf(s.Arr, 3) >= 0 && s.Name != string.Empty
                && EqualityComparer<string>.Default.Equals(s.Name, "y") && DateOnly.FromDateTime(s.Deadline).Day > 1
                && (s.Round, s.Name) is (> 1, "z") && (s.Name?.Length ?? 0) > 2
                && s.Round switch { > 3 when s.Name.Length > 1 => true, _ => false }
                && s.Votes.ToDictionary(kv => kv.Key, kv => kv.Value).Count > 0 && Array.Empty<int>().Length == 0
                && s.Arr[1..].Length > 2 && s.Name[1..3] == "ab" && s.Findings[^1].Score > 1m
                && s.Arr is [_, _, ..] && s.Findings is [{ Score: > 1m }, ..])
             .Until(s => { foreach (var (k, v) in s.Votes) { if (v > 2) return true; } return false; });
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ImpureCodeBehindExtensionsAsyncVoidLocalFunctionsAndLazy_IsReported()
    {
        var diagnostics = Run(
            """
            g.Until(s => s.Name.IsLate())
             .Until(s => { Helpers.Fire(); return true; })
             .Until(s => { bool L(int x) => s.Findings.Any(f => f.Score > Captured.Value); return L(1); })
             .Until(s => Helpers.Started.Value > s.Deadline);
            """,
            """
            public static class Ext { public static bool IsLate(this string text) => DateTime.UtcNow.Hour > text.Length; }
            public static class Helpers
            {
                public static readonly Lazy<DateTime> Started = new(() => DateTime.UtcNow);
                public static async void Fire() { Captured.Value++; await Task.Yield(); }
            }
            """);

        Assert.Equal(
            [
                "BW0028 The route reads the clock (DateTime.UtcNow) through Ext.IsLate. A rerun would route differently. Compare the time in a node and store the result, or use WaitFor with a timeout.",
                "BW0027 The route captures 'Captured.Value' through Helpers.Fire. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0030 The route blocks (Task.Yield) through Helpers.Fire. A route must return at once. Await the work in a node and store the result in the state.",
                "BW0027 The route captures 'Captured.Value' through L. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
                "BW0027 The route captures 'Helpers.Started'. A route can read only its state. Make it a const or a static readonly field of an immutable type, or write the value into the state in a node.",
            ],
            diagnostics);
    }

    public static TheoryData<string> Broken => new()
    {
        "public static class R { public static void B(Graph<int> g) => g.Until(n => n. ); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => Missing.Call(n)); }",
        "public static class C { public static readonly Missing X; } public static class R { public static void B(Graph<int> g) => g.Until(n => C.X == null); }",
        "public static class C { public static readonly List<Missing> X = new(); } public static class R { public static void B(Graph<int> g) => g.Until(n => C.X.Count > n); }",
        "public static class C { public static Missing P { get; } = new(); } public static class R { public static void B(Graph<int> g) => g.Until(n => C.P == null); }",
        "public sealed class D : Missing { public override bool R() => true; } public static class R { public static void B(Graph<D> g) => g.Until(d => d.R()); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => { var x = ; return x > n; }); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(Nope); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => new Missing<int>().Go(n)); }",
        "public interface I : IMissing { bool R(); } public sealed class D : I { public bool R() => true; } public static class R { public static void B(Graph<I> g) => g.Until(i => i.R()); }",
        "public partial class P { public partial bool R(); } public static class R { public static void B(Graph<P> g) => g.Until(p => p.R()); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => { List<int> l = l; l.Add(1); return l.Count > n; }); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => { Span<char> b = b.Slice(1); return b.Length > n; }); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => { System.Text.StringBuilder sb = sb.Append('x'); return sb.Length > n; }); }",
        "public static class R { public static void B(Graph<int> g) => g.Until(n => { List<int> a = b; List<int> b = a; a.Add(1); return n > 0; }); }",
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public async Task BrokenCode_DoesNotCrashTheAnalyzer(string body)
    {
        const string control = "\npublic static class Control { public static void B(Graph<int> g) => g.Until(n => DateTime.UtcNow.Year > n); }";
        var compilation = CSharpCompilation.Create(
            "Broken",
            [CSharpSyntaxTree.ParseText(Prelude + body + control)],
            GeneratorHarness.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var options = new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), null, true, false, false);

        var diagnostics = await compilation.WithAnalyzers([new RoutePurityAnalyzer()], options).GetAnalyzerDiagnosticsAsync();

        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
        Assert.Contains(diagnostics, d => d.Id == "BW0028" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("DateTime.UtcNow"));
    }

    private static string[] Run(string body, string types = "") =>
        AnalyzerHarness.Run(
                new RoutePurityAnalyzer(),
                [Prelude + types + "\npublic static class Routes { public static void Build(Graph<S> g) { " + body + " } }"])
            .Select(d => d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
}
