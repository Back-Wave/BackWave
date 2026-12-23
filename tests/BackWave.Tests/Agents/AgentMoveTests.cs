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

    private static SlotWork.Wait WaitAt(string node) => new("approve", null, new Route(node, State));

    [Fact]
    public void AWaitAtAMovedName_GoesOnAtTheNodeTheMoveMapsTo()
        => Assert.Equal(WaitAt("Approve"), AgentRuns.Place(WaitAt("Review"), Moving, routedBy: 1, attempt: 1, maxAttempts: 10));

    [Fact]
    public void AFork_PlacesEveryBranchAndItsJoin_AndRefusesAtItsFirstUnknownName()
    {
        var placed = Assert.IsType<SlotWork.Fork>(AgentRuns.Place(
            new SlotWork.Fork([new BranchRoute("a", "Review", State), new BranchRoute("b", "Publish", State)], new Route("Review", State)), Moving,
            routedBy: 1, attempt: 1, maxAttempts: 10));
        Assert.Equal([("a", "Approve"), ("b", "Publish")], placed.Branches.Select(b => (b.Name, b.Node)));
        Assert.Equal("Approve", placed.Then.Node);

        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(
            new SlotWork.Fork([new BranchRoute("a", "Search", State), new BranchRoute("b", "Edit", State)], new Route("Review", State)), Moving,
            routedBy: 1, attempt: 1, maxAttempts: 10));
        Assert.Equal(
            ("Search", "Its next position 'Search' is not in agent 'press-release' (version 2). The agent has: Write, Approve, Publish. "
                + "Add [AgentNode(MovedFrom = [\"Search\"])] to the node that replaces it. "
                + "In an AgentDefinition built by hand, map 'Search' to that node in its moved parameter."),
            (refused.Node, refused.Reason));
    }

    [Fact]
    public void ARouteThatAnEarlierVersionCommitted_ToANodeThisVersionLacks_IsRefusedOnItsFirstAttempt()
        => Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(WaitAt("Edit"), Moving, routedBy: 1, attempt: 1, maxAttempts: 10));

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void ARouteThatALaterVersionCommitted_ToANodeThisVersionLacks_Throws_SoAHostOfThatVersionTakesTheRetry(int attempt)
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => AgentRuns.Place(WaitAt("Edit"), Moving, routedBy: 3, attempt, maxAttempts: 10));

        Assert.Equal(
            "Its next position 'Edit' is not in agent 'press-release' (version 2), and version 3 of the agent routed the run there. "
            + "Only a host that runs version 3 or later can run the step.",
            thrown.Message);
    }

    [Theory]
    [InlineData(2, 1, 10)]
    [InlineData(2, 9, 10)]
    [InlineData(null, 9, 10)]
    [InlineData(2, 12, null)]
    public void ARouteThatThisVersionOrNoKnownVersionCommitted_ToANodeItLacks_Throws_BeforeTheLastAttempt(int? routedBy, int attempt, int? maxAttempts)
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => AgentRuns.Place(WaitAt("Edit"), Moving, routedBy, attempt, maxAttempts));

        Assert.Equal(
            "Its next position 'Edit' is not in agent 'press-release' (version 2). A host of the same version may have it, so the step retries, "
            + "and its last attempt fails the run.",
            thrown.Message);
    }

    [Theory]
    [InlineData(2, 10)]
    [InlineData(null, 10)]
    [InlineData(2, 11)]
    public void ARouteThatThisVersionOrNoKnownVersionCommitted_ToANodeItLacks_IsRefusedOnTheLastAttempt_WithBothFixes(int? routedBy, int attempt)
    {
        var refused = Assert.IsType<SlotWork.Refuse>(AgentRuns.Place(WaitAt("Edit"), Moving, routedBy, attempt, maxAttempts: 10));

        Assert.Equal(
            ("Edit", $"Its next position 'Edit' is not in agent 'press-release' (version 2), and the step has used its {attempt} attempts. "
                + "The agent has: Write, Approve, Publish. "
                + "If a deploy added 'Edit', raise [Agent(Version)] in that deploy. "
                + "If a deploy renamed or removed it, add [AgentNode(MovedFrom = [\"Edit\"])] to the node that replaces it. "
                + "In an AgentDefinition built by hand, raise its version, or map 'Edit' to that node in its moved parameter."),
            (refused.Node, refused.Reason));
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
