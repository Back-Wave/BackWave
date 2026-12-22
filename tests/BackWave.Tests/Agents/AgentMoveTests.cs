using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed class AgentMoveTests
{
    private static readonly StateAddress State = StateAddress.Of(new byte[32], [1]);

    private static Dictionary<string, AgentNode<ShiftState>> NodesOf(params string[] names)
        => names.ToDictionary(name => name, _ => (AgentNode<ShiftState>)((_, state, _) => ValueTask.FromResult<NodeResult<ShiftState>>(new NodeResult<ShiftState>.Complete(state))));

    private static readonly AgentDefinition<ShiftState> Moving = new(
        "press-release", 2, "Write", NodesOf("Write", "Approve", "Publish"), moved: new Dictionary<string, string> { ["Review"] = "Approve" });

    [Fact]
    public void ADefinition_ListsItsMoves()
        => Assert.Equal(new Dictionary<string, string> { ["Review"] = "Approve" }, Moving.Moved);

    [Fact]
    public void AWaitAtAMovedName_GoesOnAtTheNodeTheMoveMapsTo()
        => Assert.Equal(
            new SlotWork.Wait("approve", null, new Route("Approve", State)),
            AgentRuns.Place(new SlotWork.Wait("approve", null, new Route("Review", State)), Moving, routedBy: 1));

    [Fact]
    public void AFork_PlacesEveryBranchAndItsJoin_AndRefusesAtItsFirstUnknownName()
    {
        var placed = Assert.IsType<SlotWork.Fork>(AgentRuns.Place(
            new SlotWork.Fork([new BranchRoute("a", "Review", State), new BranchRoute("b", "Publish", State)], new Route("Review", State)), Moving, routedBy: 1));
        Assert.Equal([("a", "Approve"), ("b", "Publish")], placed.Branches.Select(b => (b.Name, b.Node)));
        Assert.Equal("Approve", placed.Then.Node);

        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.Fork([new BranchRoute("a", "Search", State), new BranchRoute("b", "Edit", State)], new Route("Review", State)), Moving, routedBy: 1));
        Assert.Equal(
            ("Search", "Its next position 'Search' is not in agent 'press-release' (version 2). The agent has: Approve, Publish, Write. "
                + "Add [AgentNode(MovedFrom = [\"Search\"])] to the node that replaces it."),
            (refused.Node, refused.Reason));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(2)]
    public void ARouteThatThisVersionOrAnEarlierOneCommitted_ToANodeItLacks_IsRefused(int? routedBy)
        => Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(new SlotWork.Wait("approve", null, new Route("Edit", State)), Moving, routedBy));

    [Fact]
    public void ARouteThatALaterVersionCommitted_ToANodeThisVersionLacks_Throws_SoAHostOfThatVersionTakesTheRetry()
    {
        var thrown = Assert.Throws<InvalidOperationException>(
            () => AgentRuns.Place(new SlotWork.Wait("approve", null, new Route("Edit", State)), Moving, routedBy: 3));

        Assert.Equal(
            "Its next position 'Edit' is not in agent 'press-release' (version 2), and version 3 of the agent routed the run there. "
            + "A host that runs version 3 or later takes the retry.",
            thrown.Message);
    }

    [Theory]
    [InlineData("Write", "Approve", "Agent 'press-release' moves 'Write' to 'Approve', but 'Write' is a node of the agent.")]
    [InlineData("Review", "Edit", "Agent 'press-release' moves 'Review' to 'Edit', which is not a node of the agent.")]
    public void ADefinition_RefusesAMoveFromOneOfItsNodes_OrToANameItLacks(string from, string to, string reason)
    {
        var refused = Assert.Throws<ArgumentException>(() => new AgentDefinition<ShiftState>(
            "press-release", 2, "Write", NodesOf("Write", "Approve"), moved: new Dictionary<string, string> { [from] = to }));

        Assert.Equal("moved", refused.ParamName);
        Assert.StartsWith(reason, refused.Message, StringComparison.Ordinal);
    }
}
