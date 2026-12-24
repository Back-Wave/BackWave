using System.Text.RegularExpressions;

namespace BackWave.Dashboard.Tests;

public sealed partial class OperatorWordsTests
{
    [Fact]
    public void NoPageShowsAnApiUncalledAsyncName()
    {
        var shown = new[] { "BackWave.Dashboard", "BackWave.Pro.Dashboard" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(SourceDirectory(), project), "*.razor", SearchOption.AllDirectories))
            .SelectMany(path => UncalledAsyncName().Matches(RazorComment().Replace(File.ReadAllText(path), ""))
                .Select(m => $"{Path.GetFileName(path)}: {m.Value}"))
            .ToList();

        Assert.Empty(shown);
    }

    private static string SourceDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var source = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(source, "BackWave.Dashboard")))
            {
                return source;
            }
        }
        throw new DirectoryNotFoundException("src/BackWave.Dashboard not found above the test output.");
    }

    [GeneratedRegex(@"(?<![.\w])[A-Z]\w*Async\b(?!\s*[(<])")]
    private static partial Regex UncalledAsyncName();

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorComment();
}
