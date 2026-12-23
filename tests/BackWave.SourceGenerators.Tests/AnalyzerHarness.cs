using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace BackWave.SourceGenerators.Tests;

internal static class AnalyzerHarness
{
    public static ImmutableArray<Diagnostic> Run(DiagnosticAnalyzer analyzer, string[] sources, params MetadataReference[] references)
    {
        var compilation = Compile("AnalyzerTests", sources, references);
        AssertCompiles(compilation);

        return compilation
            .WithAnalyzers([analyzer])
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter().GetResult()
            .OrderBy(d => d.Location.SourceTree?.FilePath)
            .ThenBy(d => d.Location.SourceSpan.Start)
            .ToImmutableArray();
    }

    public static MetadataReference Library(string name, string source)
    {
        var compilation = Compile(name, [source], []);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    /// <summary>A reference to another project as the IDE sees it: a compilation with source, not an image.</summary>
    public static MetadataReference ProjectInTheIde(string name, string source)
    {
        var compilation = Compile(name, [source], []);
        AssertCompiles(compilation);
        return compilation.ToMetadataReference();
    }

    private static void AssertCompiles(CSharpCompilation compilation)
    {
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, "The test source does not compile:\n" + string.Join("\n", errors.Select(e => e.ToString())));
    }

    private static CSharpCompilation Compile(string name, string[] sources, MetadataReference[] references) =>
        CSharpCompilation.Create(
            name,
            sources.Select((source, i) => CSharpSyntaxTree.ParseText(source, path: $"Source{i}.cs")),
            GeneratorHarness.MetadataReferences.Concat(references),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: true));
}
