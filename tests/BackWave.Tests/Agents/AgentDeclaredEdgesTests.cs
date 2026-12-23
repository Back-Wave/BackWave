using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed class AgentDeclaredEdgesTests
{
    private static readonly Dictionary<string, AgentNode<SupportState>> Nodes = new() { ["Plan"] = Done, ["Search"] = Done, ["Merge"] = Done };

    private static readonly Dictionary<string, string> Moves = new() { ["Gather"] = "Search" };

    [Fact]
    public void DeclaredEdgesAndPoints_AreTheTopologysEdgesAndPoints_EachEdgeOnce()
    {
        var definition = Define(
            [Edge("Plan", "fan-out#1"), Edge("fan-out#1", "Search", "web"), Edge("Search", "Merge"), Edge("Search", "Merge"), Edge("Merge", AgentTopology.Completed)],
            [new AgentTopologyPoint { Id = "fan-out#1", Kind = AgentPointKind.Fork }],
            AgentEdgeCoverage.Complete);

        Assert.Equal(AgentEdgeCoverage.Complete, definition.Topology.EdgeCoverage);
        Assert.Equal(["Merge", "Plan", "Search"], definition.Topology.Positions.Select(p => p.Id));
        Assert.Equal(
            [Edge("Plan", "fan-out#1"), Edge("fan-out#1", "Search", "web"), Edge("Search", "Merge"), Edge("Merge", AgentTopology.Completed)],
            definition.Topology.Edges);
        Assert.Equal([new AgentTopologyPoint { Id = "fan-out#1", Kind = AgentPointKind.Fork }], definition.Topology.Points);
    }

    [Fact]
    public void NoEdges_IsCoverageNone_AsBefore()
        => Assert.Equal((AgentEdgeCoverage.None, 0), (Define(null, null, AgentEdgeCoverage.None).Topology.EdgeCoverage, Define(null, null, AgentEdgeCoverage.None).Topology.Edges.Count));

    [Theory]
    [InlineData("Plan", "Gather", "edges", "but 'Gather' moved to 'Search'. An edge enters 'Search' itself.")]
    [InlineData("Gather", "Merge", "edges", "which leaves no node or point of the agent.")]
    [InlineData("Plan", "Review", "edges", "which enters no node or point of the agent, and neither Completed nor Failed.")]
    [InlineData(AgentTopology.Completed, "Plan", "edges", "which leaves no node or point of the agent.")]
    [InlineData("Plan", null, "edges", "which enters no node or point of the agent, and neither Completed nor Failed.")]
    public void AnEdgeThatLeavesOrEntersNoNode_IsRefused(string from, string? to, string parameter, string reason)
    {
        var refused = Assert.Throws<ArgumentException>(() => Define([Edge(from, to!)], null, AgentEdgeCoverage.Partial));

        Assert.Equal(parameter, refused.ParamName);
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Plan", null)]
    [InlineData(AgentTopology.Failed, null)]
    [InlineData("", null)]
    [InlineData("fan-out#1", "outer")]
    public void APointWithoutAnIdOfItsOwn_OrInAGroup_IsRefused(string id, string? group)
    {
        var refused = Assert.Throws<ArgumentException>(
            () => Define([], [new AgentTopologyPoint { Id = id, Kind = AgentPointKind.Fork, Group = group }], AgentEdgeCoverage.Partial));

        Assert.Equal("points", refused.ParamName);
    }

    [Fact]
    public void TwoPointsWithOneId_AreRefused()
    {
        var point = new AgentTopologyPoint { Id = "fan-out#1", Kind = AgentPointKind.Fork };

        Assert.Equal("points", Assert.Throws<ArgumentException>(() => Define([], [point, point], AgentEdgeCoverage.Partial)).ParamName);
    }

    [Fact]
    public void EdgesWithCoverageNone_AreRefused_AndACoverageThatIsNoValue_IsOutOfRange()
    {
        Assert.Equal("edgeCoverage", Assert.Throws<ArgumentException>(() => Define([Edge("Plan", "Merge")], null, AgentEdgeCoverage.None)).ParamName);
        Assert.Equal("edgeCoverage", Assert.Throws<ArgumentOutOfRangeException>(() => Define([], null, (AgentEdgeCoverage)7)).ParamName);
    }

    private static AgentDefinition<SupportState> Define(
        IReadOnlyList<AgentTopologyEdge>? edges, IReadOnlyList<AgentTopologyPoint>? points, AgentEdgeCoverage coverage)
        => new("declared", 1, "Plan", Nodes, moved: Moves, edges: edges, points: points, edgeCoverage: coverage);

    private static AgentTopologyEdge Edge(string from, string to, string? label = null) => new() { From = from, To = to, Label = label };

    private static ValueTask<NodeResult<SupportState>> Done(IServiceProvider services, SupportState state, AgentContext context)
        => ValueTask.FromResult<NodeResult<SupportState>>(new NodeResult<SupportState>.Complete(state));
}
