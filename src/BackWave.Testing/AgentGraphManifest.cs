using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BackWave.Testing;

/// <summary>
/// The manifest test of an agent: checks an agent's chart against a file checked in with your tests, so a pull
/// request that adds, renames, or removes a position fails in CI before it ships, and shows the change as a
/// diagram. The chart is the text that <c>AgentDefinition.Topology.ToMermaid()</c> in <c>BackWave.Pro</c> writes.
/// </summary>
/// <remarks>
/// <para>
/// A run that waits stores the id of its next position. A deploy that renames or removes a position strands the
/// runs parked at it, and a rolling deploy can route a run to a position that a host of the old version lacks.
/// So the test fails when the chart's positions change and its version does not: raise the graph's
/// <c>Version(...)</c> in the same change, and map each renamed or removed id with <c>.Moved(old, new)</c>. For an
/// <c>[Agent]</c> class, raise <c>Version</c> in its <c>[Agent]</c> attribute, and map each renamed or removed node
/// with <c>MovedFrom</c> in the <c>[AgentNode]</c> attribute of the node that replaces it. <c>MovedFrom</c> takes the
/// class's own node name, also when a graph includes the class under a prefix.
/// </para>
/// <para>
/// To accept a change, run the tests with the environment variable <c>BACKWAVE_UPDATE_MANIFESTS</c> set to
/// <c>1</c>. The test then writes the chart to the file and passes, and you commit the file. It still fails when
/// the positions changed and the version did not, and then it writes nothing.
/// </para>
/// </remarks>
public static class AgentGraphManifest
{
    /// <summary>The environment variable that, set to <c>1</c>, makes <see cref="Verify"/> write the chart and pass.</summary>
    public const string UpdateVariable = "BACKWAVE_UPDATE_MANIFESTS";

    /// <summary>
    /// Checks <paramref name="chart"/> against the manifest file at <paramref name="path"/>. It passes when the
    /// file holds the same chart. It fails with a line diff when the file is missing or holds another chart. With
    /// <c>BACKWAVE_UPDATE_MANIFESTS=1</c> it writes the chart to the file and passes instead, unless the chart's
    /// positions changed and its version did not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Line ends do not count: a file checked out with <c>\r\n</c> line ends matches.
    /// </para>
    /// <para>
    /// A relative <paramref name="path"/> is read from the test project's folder: the nearest folder at or above
    /// the source file that calls <see cref="Verify"/> that holds a <c>.csproj</c> file. So the manifest sits in the
    /// source tree, and an update writes it there. A build that maps source paths hides that folder, as
    /// <c>ContinuousIntegrationBuild</c> does on a CI server. Then the path is read from the current folder, the
    /// test's output folder, so copy the manifest there in the test project:
    /// <c>&lt;None Update="Agents/*.mmd" CopyToOutputDirectory="PreserveNewest" /&gt;</c>.
    /// </para>
    /// </remarks>
    /// <param name="chart">The agent's chart, from <c>Definition.Topology.ToMermaid()</c>.</param>
    /// <param name="path">The manifest file, such as <c>Agents/press-release.mmd</c>.</param>
    /// <param name="sourceFile">The source file that calls this method. The compiler fills it; do not pass it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="chart"/> or <paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="chart"/> does not start with the agent and version line that <c>ToMermaid()</c> writes.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The file is missing, or holds another chart, and <c>BACKWAVE_UPDATE_MANIFESTS</c> is not <c>1</c>; or the
    /// chart's positions changed and its version did not. The message says which, with a line diff and the fix.
    /// </exception>
    /// <exception cref="IOException">The file cannot be read, or written during an update.</exception>
    /// <exception cref="UnauthorizedAccessException">The test may not read the file, or write it during an update.</exception>
    /// <example>
    /// <code>
    /// public sealed class AgentChartTests
    /// {
    ///     [Fact]
    ///     public void ThePressReleaseGraph_MatchesItsCheckedInChart()
    ///         =&gt; AgentGraphManifest.Verify(PressReleaseAgent.Definition.Topology.ToMermaid(), "Agents/press-release.mmd");
    /// }
    ///
    /// // Accept a change, then commit the file:
    /// // BACKWAVE_UPDATE_MANIFESTS=1 dotnet test
    /// </code>
    /// </example>
    public static void Verify(string chart, string path, [CallerFilePath] string sourceFile = "")
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(path);
        var project = Path.IsPathRooted(path) ? null : ProjectFolder(sourceFile);
        var fromOutputFolder = !Path.IsPathRooted(path) && project is null;
        var file = project is null ? Path.GetFullPath(path) : Path.Combine(project, path);
        var recorded = File.Exists(file) ? File.ReadAllText(file) : null;
        var update = Environment.GetEnvironmentVariable(UpdateVariable) == "1";
        switch (ManifestCheck.Judge(recorded, chart, update, file, fromOutputFolder))
        {
            case ManifestCheck.Verdict.Write write:
                if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } folder)
                {
                    Directory.CreateDirectory(folder);
                }
                File.WriteAllText(file, write.Text);
                break;
            case ManifestCheck.Verdict.Fail fail:
                throw new InvalidOperationException(fail.Message);
        }
    }

    private static string? ProjectFolder(string sourceFile)
    {
        for (var folder = Path.GetDirectoryName(sourceFile); folder is { Length: > 0 } && Directory.Exists(folder); folder = Path.GetDirectoryName(folder))
        {
            if (Directory.EnumerateFiles(folder, "*.csproj").Any())
            {
                return folder;
            }
        }
        return null;
    }
}

/// <summary>The decision of the manifest test, as a pure function of the file's text, the chart, and the update flag.</summary>
internal static partial class ManifestCheck
{
    internal abstract record Verdict
    {
        public sealed record Pass : Verdict;

        public sealed record Write(string Text) : Verdict;

        public sealed record Fail(string Message) : Verdict;
    }

    /// <summary>The agent, version, and positions a chart's first two lines name.</summary>
    internal sealed record Header(string Agent, int Version, IReadOnlySet<string> Positions)
    {
        public static Header? Of(string chart)
        {
            var lines = chart.Split('\n', 3);
            if (lines.Length < 2 || AgentLine().Match(lines[0].TrimEnd('\r')) is not { Success: true } agent)
            {
                return null;
            }
            var positions = lines[1].TrimEnd('\r').StartsWith(PositionsPrefix, StringComparison.Ordinal)
                ? lines[1].TrimEnd('\r')[PositionsPrefix.Length..].Split(", ", StringSplitOptions.RemoveEmptyEntries)
                : [];
            return int.TryParse(agent.Groups[2].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version)
                ? new Header(agent.Groups[1].Value, version, positions.ToHashSet(StringComparer.Ordinal))
                : null;
        }
    }

    private const string PositionsPrefix = "%% positions: ";

    public static Verdict Judge(string? recorded, string chart, bool update, string file, bool fromOutputFolder = false)
    {
        var current = Header.Of(chart) ?? throw new ArgumentException(
            "The chart does not start with the line '%% agent <name>, version <n>'. Pass the text of AgentDefinition.Topology.ToMermaid().", nameof(chart));
        var text = Normalized(chart);
        if (recorded is not null && Normalized(recorded) == text)
        {
            return new Verdict.Pass();
        }
        var diff = Diff(recorded is null ? [] : Lines(Normalized(recorded)), Lines(text), file);
        if (recorded is not null && Header.Of(Normalized(recorded)) is { } before && before.Version == current.Version && !before.Positions.SetEquals(current.Positions))
        {
            var added = current.Positions.Where(p => !before.Positions.Contains(p)).ToList();
            var removed = before.Positions.Where(p => !current.Positions.Contains(p)).ToList();
            var moves = removed.Count == 0 ? "" : $" For each renamed or removed id a run may wait at, add .Moved(\"<old id>\", \"<new id>\") to the graph: {string.Join(", ", removed)}. " +
                "When an [Agent] class renamed one of its nodes, add [AgentNode(MovedFrom = [\"<old node name>\"])] to the node that replaces it instead, " +
                "with the class's own node name, without the prefix of an include.";
            return new Verdict.Fail(
                $"The positions of agent '{current.Agent}' changed, and its version is still {current.Version}" +
                $" (added: {Listed(added)}; removed: {Listed(removed)}). A rolling deploy needs a raised version for each added, renamed, or removed position, " +
                $"so a host of the old version does not take a run routed to a position it lacks. Raise the Version(...) of graph '{current.Agent}', or the Version in its [Agent] attribute when agent '{current.Agent}' is an [Agent] class, to {current.Version + 1}.{moves} " +
                $"Then rerun with {AgentGraphManifest.UpdateVariable}=1 to write {file}.\n{diff}");
        }
        if (update)
        {
            return new Verdict.Write(text);
        }
        return new Verdict.Fail(recorded is null
            ? fromOutputFolder
                ? $"The manifest {file} of agent '{current.Agent}' is not in the test's output folder. The build maps source paths, as ContinuousIntegrationBuild does, "
                  + $"so a relative path is read from the output folder. Copy the manifest there in the test project: <None Update=\"...\" CopyToOutputDirectory=\"PreserveNewest\" />.\n{diff}"
                : $"The manifest {file} of agent '{current.Agent}' does not exist. Rerun with {AgentGraphManifest.UpdateVariable}=1 to write it, then commit it.\n{diff}"
            : $"The chart of agent '{current.Agent}' differs from its manifest {file}. If the change is meant, rerun with {AgentGraphManifest.UpdateVariable}=1 to write it, then commit it.\n{diff}");
    }

    private static string Listed(List<string> ids) => ids.Count == 0 ? "none" : string.Join(", ", ids);

    private static string Normalized(string text)
    {
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return lf.EndsWith('\n') ? lf : lf + "\n";
    }

    private static string[] Lines(string text) => text[..^1].Split('\n');

    /// <summary>
    /// The lines that differ between <paramref name="before"/> and <paramref name="after"/>, from a longest common
    /// subsequence: <c>-</c> for a line only the file has, <c>+</c> for a line only the chart has, and up to two
    /// equal lines around each change.
    /// </summary>
    internal static string Diff(string[] before, string[] after, string file)
    {
        var common = new int[before.Length + 1, after.Length + 1];
        for (var i = before.Length - 1; i >= 0; i--)
        {
            for (var j = after.Length - 1; j >= 0; j--)
            {
                common[i, j] = before[i] == after[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }
        var lines = new List<(char Mark, string Line)>();
        int x = 0, y = 0;
        while (x < before.Length || y < after.Length)
        {
            if (x < before.Length && y < after.Length && before[x] == after[y])
            {
                lines.Add((' ', before[x++]));
                y++;
            }
            else if (x < before.Length && (y == after.Length || common[x + 1, y] >= common[x, y + 1]))
            {
                lines.Add(('-', before[x++]));
            }
            else
            {
                lines.Add(('+', after[y++]));
            }
        }
        var text = new StringBuilder($"--- {file}\n+++ the chart\n");
        var shown = -1;
        for (var k = 0; k < lines.Count; k++)
        {
            var near = Enumerable.Range(Math.Max(0, k - 2), Math.Min(lines.Count, k + 3) - Math.Max(0, k - 2)).Any(n => lines[n].Mark != ' ');
            if (!near)
            {
                continue;
            }
            if (shown < k - 1)
            {
                text.Append("...\n");
            }
            text.Append(lines[k].Mark).Append(' ').Append(lines[k].Line).Append('\n');
            shown = k;
        }
        return text.ToString();
    }

    [GeneratedRegex(@"^%% agent (.*), version (\d+)$")]
    private static partial Regex AgentLine();
}
