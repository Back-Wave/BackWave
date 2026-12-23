using System.Globalization;
using BackWave.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BackWave.SourceGenerators.Tests;

public sealed class AgentGeneratorTests
{
    private const string Usings = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using BackWave.Pro.Agents;

        namespace Demo;

        public sealed record S(int N);

        """;

    [Fact]
    public void AValidAgent_GeneratesADefinitionAndTypedResults_ThatCompile()
    {
        var (generator, compilation) = Run(Usings + """
            [Agent("demo", Version = 3, Requires = ["payments.refund"])]
            public partial class DemoAgent
            {
                [AgentNode]
                public NodeResult<S> Pay(S state) => state.N > 0
                    ? Effect(state, new Refund("order-7", state.N), then: Next.Paid)
                    : Effect(state, new Proposal("payments.refund", System.Text.Json.JsonDocument.Parse("{}").RootElement), then: Next.Paid);

                [AgentNode]
                public NodeResult<S> Paid(S state, AgentContext context) => context.Outcome<Receipt>() switch
                {
                    EffectOutcome<Receipt>.Succeeded succeeded => Complete(state with { N = succeeded.Result.Cents }),
                    _ => Fail("not refunded"),
                };

                [AgentNode(Start = true)]
                public NodeResult<S> First(S state) => Next.Second(state);

                [AgentNode]
                public Task<NodeResult<S>> Second(S state, AgentContext context) => Task.FromResult(Next.Third(state));

                [AgentNode]
                public ValueTask<NodeResult<S>> Third(S state) => new(state.N > 0 ? Complete(state) : Fail("empty"));

                [AgentNode]
                public NodeResult<S> Spread(S state) => FanOut(Next.Third(state), ("a", Next.First(state)), ("b", Next.Second(state)));

                [AgentNode]
                public NodeResult<S> Pause(S state) => state.N > 0
                    ? Delay(System.TimeSpan.FromMinutes(state.N), Next.First(state))
                    : Delay(System.DateTimeOffset.UnixEpoch, Next.Second(state));

                [AgentNode]
                public NodeResult<S> Ask(S state, AgentContext context) => context.Signal<Go>() is { } go
                    ? Next.First(state with { N = go.Steps })
                    : state.N > 0 ? Suspend.For<Go>(state, System.TimeSpan.FromDays(1)) : Suspend.For<Go>(state);
            }

            [AgentSignal("go")]
            public sealed partial record Go(int Steps);

            public sealed record Receipt(int Cents);

            [Effect("payments.refund", Requires = ["payments.refund"])]
            public sealed partial record Refund(string OrderId, int Cents) : IEffect<Receipt>;

            public static class Probe
            {
                public static AgentDefinition Read() => Read<DemoAgent>();

                public static string Name() => NameOf<Go>();

                public static (string, IReadOnlyList<string>) Effect() => (EffectOf<Refund>(), CapabilitiesOf<Refund>());

                private static string EffectOf<T>() where T : IEffectContract => T.EffectName;

                private static IReadOnlyList<string> CapabilitiesOf<T>() where T : IEffectContract => T.RequiredCapabilities;

                private static AgentDefinition Read<T>() where T : IAgent<S> => T.Definition;

                private static string NameOf<T>() where T : IAgentSignal => T.SignalName;
            }
            """);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("public class Plain { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }", "must be partial")]
    [InlineData("public partial class Many<T> { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }", "non-generic")]
    [InlineData("public partial class Unnamed { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }", "non-empty agent name")]
    [InlineData("public partial record Rec { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }", "not a record")]
    public void AnInvalidAgentClass_ReportsBW0020(string declaration, string reason)
    {
        var attribute = declaration.Contains("Unnamed", StringComparison.Ordinal) ? "[Agent(\"\")]" : "[Agent(\"x\")]";

        var diagnostic = Assert.Single(Run(Usings + attribute + "\n" + declaration).Generator);

        Assert.Equal("BW0020", diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[AgentNode] public NodeResult<S> A(S s) => null!;", "0")]
    [InlineData("[AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; [AgentNode(Start = true)] public NodeResult<S> B(S s) => null!;", "2")]
    public void AnAgentWithoutExactlyOneStartNode_ReportsBW0021(string nodes, string count)
    {
        var diagnostic = Assert.Single(Run(Usings + "[Agent(\"x\")] public partial class X { " + nodes + " }").Generator);

        Assert.Equal("BW0021", diagnostic.Id);
        Assert.Contains($"marks {count}", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public int A(S s) => 0;", "must return NodeResult")]
    [InlineData("public NodeResult<S> A(S s, int extra) => null!;", "optionally an AgentContext")]
    [InlineData("public NodeResult<S> A(string s) => null!;", "takes the state type it returns")]
    [InlineData("public static NodeResult<S> A(S s) => null!;", "non-static")]
    [InlineData("public NodeResult<S> Complete(S s) => null!;", "Rename it")]
    [InlineData("public NodeResult<S> FanOut(S s) => null!;", "Rename it")]
    [InlineData("public NodeResult<S> Delay(S s) => null!;", "Rename it")]
    [InlineData("public NodeResult<string> A(string s) => null!;", "Every node takes the same state type")]
    [InlineData("public NodeResult<S> Begin(S s, AgentContext context) => null!;", "cannot be overloaded")]
    public void AnInvalidNodeMethod_ReportsBW0022(string node, string reason)
    {
        var diagnostic = Assert.Single(Run(Usings + """
            [Agent("x")]
            public partial class X
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Begin(S s) => null!;

                [AgentNode]
            """ + node + "\n}").Generator);

        Assert.Equal("BW0022", diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ANodeThatMovedFrom_EmitsTheMoveIntoTheDefinition_ThatCompiles()
    {
        var (generator, compilation, sources) = RunWithSources(Usings + """
            [Agent("press-release", Version = 2)]
            public partial class PressRelease
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Write(S s) => Next.Approve(s);

                [AgentNode(MovedFrom = ["Review", "Edit"])]
                public NodeResult<S> Approve(S s) => Next.Publish(s);

                [AgentNode(MovedFrom = ["Ship"])]
                public NodeResult<S> Publish(S s) => Complete(s);
            }
            """);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("""
                        global::System.Array.Empty<string>(),
                        new global::System.Collections.Generic.Dictionary<string, string>
                        {
                            ["Review"] = "Approve",
                            ["Edit"] = "Approve",
                            ["Ship"] = "Publish",
                        });
            """, Assert.Single(sources), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[AgentNode(MovedFrom = [\"Begin\"])] public NodeResult<S> A(S s) => null!;", "moves from 'Begin', which is a node of the agent")]
    [InlineData("[AgentNode(MovedFrom = [\"\"])] public NodeResult<S> A(S s) => null!;", "moves from an empty name")]
    [InlineData(
        "[AgentNode(MovedFrom = [\"Old\"])] public NodeResult<S> A(S s) => null!; [AgentNode(MovedFrom = [\"Old\"])] public NodeResult<S> B(S s) => null!;",
        "'B' moves from 'Old', which node 'A' also moves from")]
    public void AnInvalidMove_ReportsBW0022(string nodes, string reason)
    {
        var diagnostic = Assert.Single(Run(Usings + """
            [Agent("x")]
            public partial class X
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Begin(S s) => null!;

            """ + nodes + "\n}").Generator);

        Assert.Equal("BW0022", diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Agent(\"x\")]", "[AgentNode] public static NodeResult<S> Broken(S s) => Complete(s);", "BW0022")]
    [InlineData("[Agent(\"x\")]", "[AgentNode] public NodeResult<S> Broken(string s) => Next.Begin(new S(0));", "BW0022")]
    [InlineData("[Agent(\"x\")]", "[AgentNode(Start = true)] public NodeResult<S> Again(S s) => Next.Begin(s);", "BW0021")]
    [InlineData("[Agent(\"x\")]", "private readonly string Resolve = \"\";", "BW0022")]
    [InlineData("[Agent(\"\")]", "", "BW0020")]
    [InlineData("[Agent(\"x\", Version = 0)]", "", "BW0020")]
    public void AnAgentWithAnError_StillGetsItsRoutingHelpers_SoTheGeneratorsErrorIsTheOnlyOne(string attribute, string member, string id)
    {
        var (generator, compilation) = Run(Usings + attribute + """

            public partial class X
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Begin(S s) => s.N > 0 ? Next.Work(s) : Complete(s);

                [AgentNode]
                public NodeResult<S> Work(S s) => s.N < 0 ? Fail("negative")
                    : s.N > 9 ? FanOut(Next.Begin(s), ("a", Next.Work(s)))
                    : s.N > 5 ? Delay(System.TimeSpan.FromMinutes(1), Next.Begin(s))
                    : s.N > 3 ? Suspend.For<Go>(s)
                    : Next.Begin(s with { N = s.N + 1 });

            """ + member + """

            }

            [AgentSignal("go")]
            public sealed partial record Go(int Steps);
            """);

        Assert.Equal(id, Assert.Single(generator).Id);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("public int Next { get; set; }")]
    [InlineData("private readonly string Resolve = \"\";")]
    [InlineData("public void Fail() { }")]
    [InlineData("private sealed class Definition;")]
    [InlineData("public static int Suspend() => 0;")]
    [InlineData("private static NodeResult<S> Complete(S s) => null!;")]
    [InlineData("public void Fail(string why) { }")]
    [InlineData("public void Effect() { }")]
    public void AnyMemberWithAReservedName_ReportsBW0022_AndNoHelperClashesWithIt(string member)
    {
        var (generator, compilation) = Run(Usings + """
            [Agent("x")]
            public partial class X
            {
                [AgentNode(Start = true)]
                public NodeResult<S> Begin(S s) => null!;

            """ + member + "\n}");

        var diagnostic = Assert.Single(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("BW0022", diagnostic.Id);
        Assert.StartsWith("Member '", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("Rename it", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ASignalRecord_GetsItsNameFromTheAttribute()
    {
        var (generator, compilation) = Run(Usings + """
            [AgentSignal("approve-scope")]
            public sealed partial record ApproveScope(bool Approved);

            public static class Probe
            {
                public static string Name() => NameOf<ApproveScope>();

                private static string NameOf<T>() where T : IAgentSignal => T.SignalName;
            }
            """);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("[AgentSignal(\"x\")] public sealed record NotPartial(int A);", "must be partial")]
    [InlineData("[AgentSignal(\"x\")] public partial class NotARecord;", "must be a record class")]
    [InlineData("[AgentSignal(\"x\")] public partial record struct Value(int A);", "must be a record class")]
    [InlineData("[AgentSignal(\"x\")] public partial record Generic<T>(T A);", "non-generic")]
    [InlineData("public partial class Outer { [AgentSignal(\"x\")] public partial record Inner; }", "non-nested")]
    [InlineData("[AgentSignal(\"\")] public partial record Empty;", "signal name of 1 to 128")]
    [InlineData("[AgentSignal(\"child:mine\")] public partial record ChildNamed;", "'child:'")]
    [InlineData("[AgentSignal(\"approval:mine\")] public partial record ApprovalNamed;", "'approval:'")]
    public void AnInvalidSignal_ReportsBW0024(string declaration, string reason)
    {
        var diagnostic = Assert.Single(Run(Usings + declaration).Generator);

        Assert.Equal("BW0024", diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void TwoSignalsWithOneName_WarnBW0025OnEach_SinceTwoAgentsMayEachListOne()
    {
        var diagnostics = Run(Usings + """
            [AgentSignal("approve")] public sealed partial record Approve(bool Yes);
            [AgentSignal("approve")] public sealed partial record AlsoApprove(string By);
            [AgentSignal("reject")] public sealed partial record Reject(string Why);
            """).Generator;

        Assert.Equal(2, diagnostics.Count);
        Assert.All(diagnostics, d => Assert.Equal(("BW0025", DiagnosticSeverity.Warning), (d.Id, d.Severity)));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Approve'", StringComparison.Ordinal) && d.GetMessage().Contains("AlsoApprove", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'AlsoApprove'", StringComparison.Ordinal) && d.GetMessage().Contains("Approve", StringComparison.Ordinal));
    }

    [Fact]
    public void ASignalNameLongerThanAWaitKey_ReportsBW0024()
    {
        var diagnostic = Assert.Single(Run(Usings + $"[AgentSignal(\"{new string('n', 129)}\")] public partial record Long;").Generator);

        Assert.Equal("BW0024", diagnostic.Id);
    }

    [Fact]
    public void AnEffectRecord_GetsItsNameAndRequiredCapabilitiesFromTheAttribute()
    {
        var (generator, compilation, sources) = RunWithSources(Usings + """
            public sealed record Receipt(string Id);

            [Effect("payments.refund", Requires = ["payments.refund", "payments.read"])]
            public sealed partial record Refund(string OrderId) : IEffect<Receipt>;

            [Effect("audit.ping")]
            public sealed partial record Ping : IEffect<Receipt>;
            """);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
        var refund = Assert.Single(sources, s => s.Contains("partial record Refund", StringComparison.Ordinal));
        Assert.Contains("EffectName => \"payments.refund\";", refund, StringComparison.Ordinal);
        Assert.Contains("new string[] { \"payments.refund\", \"payments.read\" }", refund, StringComparison.Ordinal);
        Assert.Contains("=> global::System.Array.Empty<string>();", Assert.Single(sources, s => s.Contains("partial record Ping", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiresOfNull_ReadsAsNoCapability_OnAnEffectAndAnAgent()
    {
        var (generator, compilation, sources) = RunWithSources(Usings + """
            public sealed record Receipt(string Id);

            [Effect("audit.ping", Requires = null)]
            public sealed partial record Ping : IEffect<Receipt>;

            [Agent("pinger", Requires = null)]
            public partial class Pinger { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }
            """);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("=> global::System.Array.Empty<string>();", Assert.Single(sources, s => s.Contains("partial record Ping", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains(sources, s => s.Contains("partial class Pinger", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[Effect(\"x\")] public sealed record NotPartial(int A) : IEffect<int>;", "must be partial")]
    [InlineData("[Effect(\"x\")] public partial class NotARecord : IEffect<int>;", "must be a record class")]
    [InlineData("[Effect(\"x\")] public partial record Generic<T>(T A) : IEffect<int>;", "non-generic")]
    [InlineData("[Effect(\"x\")] public partial record NoResult(int A);", "must implement IEffect<TResult> once")]
    [InlineData("[Effect(\"x\")] public partial record TwoResults(int A) : IEffect<int>, IEffect<string>;", "must implement IEffect<TResult> once")]
    [InlineData("[Effect(\"\")] public partial record Empty : IEffect<int>;", "effect name of 1 to 128")]
    [InlineData("[Effect(\"x\", Requires = [\"has space\"])] public partial record Spaced : IEffect<int>;", "requires capability 'has space'")]
    public void AnInvalidEffect_ReportsBW0026(string declaration, string reason)
    {
        var diagnostic = Assert.Single(Run(Usings + declaration).Generator);

        Assert.Equal("BW0026", diagnostic.Id);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentThatRequiresACapabilityThatCannotIndexARun_ReportsBW0020()
    {
        var diagnostic = Assert.Single(Run(Usings + """
            [Agent("x", Requires = ["payments refund"])]
            public partial class X { [AgentNode(Start = true)] public NodeResult<S> A(S s) => null!; }
            """).Generator);

        Assert.Equal("BW0020", diagnostic.Id);
        Assert.Contains("requires capability 'payments refund'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ANodeOutsideAnAgentClass_ReportsBW0023()
    {
        var diagnostic = Assert.Single(Run(Usings + "public class Y { [AgentNode] public NodeResult<S> A(S s) => null!; }").Generator);

        Assert.Equal("BW0023", diagnostic.Id);
    }

    [Fact]
    public void APublicAgent_InAProjectThatGeneratesDocs_GetsNoWarningOnItsGeneratedMembers()
    {
        var (generator, compilation) = Run(Usings + """
            /// <summary>A documented agent.</summary>
            [Agent("documented", Requires = ["payments.refund"])]
            public partial class DocumentedAgent
            {
                /// <summary>Starts.</summary>
                /// <param name="state">The state.</param>
                /// <param name="context">The context.</param>
                /// <returns>What comes next.</returns>
                [AgentNode(Start = true)]
                public NodeResult<S> Start(S state, AgentContext context) => context.Signal<Ready>() is null
                    ? Suspend.For<Ready>(state)
                    : Effect(state, new Pay(state.N), then: Next.End);

                /// <summary>Ends.</summary>
                /// <param name="state">The state.</param>
                /// <returns>The end.</returns>
                [AgentNode]
                public NodeResult<S> End(S state) => Complete(state);
            }

            /// <summary>A documented signal.</summary>
            /// <param name="Go">Whether to go.</param>
            [AgentSignal("ready")]
            public sealed partial record Ready(bool Go);

            /// <summary>A documented effect.</summary>
            /// <param name="Cents">The amount.</param>
            [Effect("payments.refund", Requires = ["payments.refund"])]
            public sealed partial record Pay(int Cents) : IEffect<S>;
            """, DocumentationMode.Diagnose);

        Assert.Empty(generator);
        Assert.DoesNotContain(compilation, d => d.Severity >= DiagnosticSeverity.Warning && d.Location.SourceTree!.FilePath.EndsWith(".g.cs", StringComparison.Ordinal));
        Assert.Contains(compilation, d => d.Id == "CS1591" && d.GetMessage(CultureInfo.InvariantCulture).EndsWith("'S'", StringComparison.Ordinal));
    }

    private static (IReadOnlyList<Diagnostic> Generator, IReadOnlyList<Diagnostic> Compilation) Run(
        string source, DocumentationMode documentation = DocumentationMode.Parse)
    {
        var (generator, compilation, _) = RunWithSources(source, documentation);
        return (generator, compilation);
    }

    private static (IReadOnlyList<Diagnostic> Generator, IReadOnlyList<Diagnostic> Compilation, IReadOnlyList<string> Sources) RunWithSources(
        string source, DocumentationMode documentation = DocumentationMode.Parse)
    {
        var parseOptions = CSharpParseOptions.Default.WithDocumentationMode(documentation);
        var compilation = CSharpCompilation.Create(
            "AgentGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            GeneratorHarness.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new AgentGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (diagnostics, output.GetDiagnostics(), [.. output.SyntaxTrees.Skip(1).Select(tree => tree.ToString())]);
    }
}
