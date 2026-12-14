using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BackWave.SourceGenerators.Tests;

/// <summary>
/// A store reads a hold's scope as one of the kinds BackWave defines, so another assembly must not be able to
/// add a kind. The record's generated copy constructor is protected, which a private constructor alone does not
/// close.
/// </summary>
public sealed class GovernanceHoldScopeClosureTests
{
    [Fact]
    public void AnotherAssembly_CannotDeriveAHoldScope_ThroughTheCopyConstructor()
    {
        const string source = """
            using BackWave.Storage;

            public sealed record Stranger : GovernanceHoldScope
            {
                public Stranger() : base((GovernanceHoldScope)null!)
                {
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "OutsideBackWave",
            [CSharpSyntaxTree.ParseText(source)],
            GeneratorHarness.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct();

        Assert.Equal(["CS0534"], errors);
    }
}
