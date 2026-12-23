using BackWave.Testing;

namespace BackWave.Testing.Tests;

public sealed class AgentGraphManifestTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("fl-f11-manifest-");

    private static string Chart(int version, params string[] positions) =>
        $"%% agent press-release, version {version}\n%% positions: {string.Join(", ", positions)}\nstateDiagram-v2\n    direction LR\n"
        + $"    [*] --> {positions[0]}\n" + string.Concat(positions.Select(p => $"    state \"{p}\" as {p}\n"));

    private string PathOf(string name) => Path.Combine(_folder.FullName, name);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);
        _folder.Delete(recursive: true);
    }

    public AgentGraphManifestTests() => Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);

    private static void Updating(Action verify)
    {
        Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, "1");
        try
        {
            verify();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentGraphManifest.UpdateVariable, null);
        }
    }

    [Fact]
    public void TheSameChart_Passes()
    {
        var path = PathOf("same.mmd");
        File.WriteAllText(path, Chart(1, "draft", "review"));

        AgentGraphManifest.Verify(Chart(1, "draft", "review"), path);
    }

    [Fact]
    public void AFileWithWindowsLineEnds_MatchesTheChart()
    {
        var path = PathOf("crlf.mmd");
        File.WriteAllText(path, Chart(1, "draft", "review").Replace("\n", "\r\n", StringComparison.Ordinal));

        AgentGraphManifest.Verify(Chart(1, "draft", "review"), path);
    }

    [Fact]
    public void AMissingFile_FailsWithTheWholeChartAsAddedLines_AndWritesNothing()
    {
        var path = PathOf("missing.mmd");

        var failed = Assert.Throws<InvalidOperationException>(() => AgentGraphManifest.Verify(Chart(1, "draft"), path));

        Assert.Equal(
            $"The manifest {path} of agent 'press-release' does not exist. Rerun with BACKWAVE_UPDATE_MANIFESTS=1 to write it, then commit it.\n"
                + $"--- {path}\n+++ the chart\n"
                + "+ %% agent press-release, version 1\n+ %% positions: draft\n+ stateDiagram-v2\n+     direction LR\n+     [*] --> draft\n+     state \"draft\" as draft\n",
            failed.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AMissingFile_IsWrittenAndPasses_WhenUpdating()
    {
        var path = PathOf(Path.Combine("charts", "new.mmd"));

        Updating(() => AgentGraphManifest.Verify(Chart(1, "draft"), path));

        Assert.Equal(Chart(1, "draft"), File.ReadAllText(path));
    }

    [Fact]
    public void AChangedChart_FailsWithALineDiff_AndKeepsTheFile()
    {
        var path = PathOf("changed.mmd");
        var recorded = Chart(1, "draft", "review", "publish") + "    draft --> review\n    review --> publish\n    publish --> [*]\n";
        File.WriteAllText(path, recorded);
        var chart = Chart(1, "draft", "review", "publish") + "    draft --> review\n    review --> publish : approved\n    publish --> [*]\n";

        var failed = Assert.Throws<InvalidOperationException>(() => AgentGraphManifest.Verify(chart, path));

        Assert.Equal(
            $"The chart of agent 'press-release' differs from its manifest {path}. If the change is meant, rerun with BACKWAVE_UPDATE_MANIFESTS=1 to write it, then commit it.\n"
                + $"--- {path}\n+++ the chart\n"
                + "...\n"
                + "      state \"publish\" as publish\n"
                + "      draft --> review\n"
                + "-     review --> publish\n"
                + "+     review --> publish : approved\n"
                + "      publish --> [*]\n",
            failed.Message);
        Assert.Equal(recorded, File.ReadAllText(path));
    }

    [Fact]
    public void AChangedChart_IsWrittenAndPasses_WhenUpdating()
    {
        var path = PathOf("accepted.mmd");
        File.WriteAllText(path, Chart(1, "draft", "review"));

        Updating(() => AgentGraphManifest.Verify(Chart(2, "draft", "editor-review"), path));

        Assert.Equal(Chart(2, "draft", "editor-review"), File.ReadAllText(path));
    }

    [Fact]
    public void ChangedPositionsUnderTheSameVersion_FailEvenWhenUpdating_AndWriteNothing()
    {
        var path = PathOf("same-version.mmd");
        File.WriteAllText(path, Chart(3, "draft", "editor-review"));

        var failed = Assert.Throws<InvalidOperationException>(() => Updating(() => AgentGraphManifest.Verify(Chart(3, "draft", "review", "publish"), path)));

        Assert.StartsWith(
            "The positions of agent 'press-release' changed, and its version is still 3 (added: review, publish; removed: editor-review). "
                + "A rolling deploy needs a raised version for each added, renamed, or removed position, so a host of the old version does not take a run "
                + "routed to a position it lacks. Raise the Version(...) of graph 'press-release', or the Version in its [Agent] attribute "
                + "when agent 'press-release' is an [Agent] class, to 4. "
                + "For each renamed or removed id a run may wait at, add .Moved(\"<old id>\", \"<new id>\") to the graph: editor-review. "
                + "When an [Agent] class renamed one of its nodes, add [AgentNode(MovedFrom = [\"<old node name>\"])] to the node that replaces it instead, "
                + "with the class's own node name, without the prefix of an include. "
                + $"Then rerun with BACKWAVE_UPDATE_MANIFESTS=1 to write {path}.\n--- {path}\n",
            failed.Message);
        Assert.Equal(Chart(3, "draft", "editor-review"), File.ReadAllText(path));
    }

    [Fact]
    public void PositionsInAnotherOrder_AreNotAPositionChange()
    {
        var path = PathOf("reordered.mmd");
        File.WriteAllText(path, Chart(1, "draft", "review"));

        Updating(() => AgentGraphManifest.Verify(Chart(1, "review", "draft"), path));

        Assert.Equal(Chart(1, "review", "draft"), File.ReadAllText(path));
    }

    [Fact]
    public void ARelativePath_IsReadFromTheProjectFolderOfTheCallingSourceFile()
    {
        File.WriteAllText(PathOf("Tests.csproj"), "<Project />");
        Directory.CreateDirectory(PathOf(Path.Combine("Agents", "Graphs")));
        File.WriteAllText(PathOf(Path.Combine("Agents", "press-release.mmd")), Chart(1, "draft"));

        AgentGraphManifest.Verify(
            Chart(1, "draft"), Path.Combine("Agents", "press-release.mmd"), sourceFile: PathOf(Path.Combine("Agents", "Graphs", "AgentChartTests.cs")));
    }

    [Fact]
    public void ARelativePath_IsReadFromTheCurrentFolder_WhenTheBuildMapsTheSourceFilesFolderAway()
    {
        var name = $"fl-f11-{Guid.NewGuid():N}.mmd";
        File.WriteAllText(name, Chart(1, "draft"));
        try
        {
            AgentGraphManifest.Verify(Chart(1, "draft"), name, sourceFile: "/_/tests/Agents/AgentChartTests.cs");
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Fact]
    public void AMissingManifest_WhenTheBuildMapsTheSourceFilesFolderAway_SaysToCopyItToTheOutputFolder()
    {
        var name = $"fl-f11-{Guid.NewGuid():N}.mmd";

        var failed = Assert.Throws<InvalidOperationException>(
            () => AgentGraphManifest.Verify(Chart(1, "draft"), name, sourceFile: "/_/tests/Agents/AgentChartTests.cs"));

        Assert.StartsWith(
            $"The manifest {Path.GetFullPath(name)} of agent 'press-release' is not in the test's output folder. The build maps source paths, as "
            + "ContinuousIntegrationBuild does, so a relative path is read from the output folder. Copy the manifest there in the test project: "
            + "<None Update=\"...\" CopyToOutputDirectory=\"PreserveNewest\" />.\n",
            failed.Message);
        Assert.False(File.Exists(name));
    }

    [Fact]
    public void AManifestWithAVersionPastInt_ReadsAsHavingNoHeader()
    {
        var path = PathOf("press-release.mmd");
        File.WriteAllText(path, Chart(1, "draft").Replace("version 1", "version 99999999999", StringComparison.Ordinal));

        var failed = Assert.Throws<InvalidOperationException>(() => AgentGraphManifest.Verify(Chart(1, "review"), path));

        Assert.StartsWith($"The chart of agent 'press-release' differs from its manifest {path}.", failed.Message);
    }

    [Fact]
    public void AChartWithoutTheAgentLine_IsRefused()
    {
        var refused = Assert.Throws<ArgumentException>(() => AgentGraphManifest.Verify("stateDiagram-v2\n", PathOf("any.mmd")));

        Assert.Equal("chart", refused.ParamName);
    }
}
