namespace BackWave.Pro.Agents;

/// <summary>
/// The shape of an agent, read from its definition: its positions, the position a run starts at, the labeled
/// edges a run can take, and the groups that hold positions. A tool or a dashboard draws the agent from it, and
/// <see cref="ToMermaid"/> writes it as a chart that GitHub and most doc sites show as a diagram.
/// </summary>
/// <remarks>
/// An agent written with <see cref="AgentGraph{TState}"/> declares every edge, except between the nodes of an
/// <see cref="AgentAttribute"/> class that it includes, because the class's own code picks its next node. An
/// <see cref="AgentAttribute"/> class, or a definition built by hand, routes in code: its topology has its
/// positions and its start, and no edges. <see cref="EdgeCoverage"/> says which of the three a topology is.
/// </remarks>
public sealed class AgentTopology
{
    /// <summary>The target of an edge that ends the run as completed. No position or point has this id.</summary>
    public const string Completed = "[complete]";

    /// <summary>The target of an edge that ends the run as failed. No position or point has this id.</summary>
    public const string Failed = "[fail]";

    internal AgentTopology(
        string agent, int version, string start, IReadOnlyList<AgentTopologyPosition> positions, IReadOnlyList<AgentTopologyPoint> points,
        IReadOnlyList<AgentTopologyEdge> edges, IReadOnlyList<AgentTopologyGroup> groups, AgentEdgeCoverage edgeCoverage)
    {
        Agent = agent;
        Version = version;
        Start = start;
        Positions = positions;
        Points = points;
        Edges = edges;
        Groups = groups;
        EdgeCoverage = edgeCoverage;
    }

    /// <summary>The agent's name.</summary>
    public string Agent { get; }

    /// <summary>The definition version every new run records.</summary>
    public int Version { get; }

    /// <summary>The id of the position a new run starts at.</summary>
    public string Start { get; }

    /// <summary>
    /// Every position. A graph lists them in the order a run first reaches them, which reads like the chain. A
    /// class lists them in ordinal order.
    /// </summary>
    public IReadOnlyList<AgentTopologyPosition> Positions { get; }

    /// <summary>
    /// The points where a route decides or fans out without a position of its own: the choice of each
    /// <c>Branch</c>, the choice at the end of each <c>Repeat</c> loop, and the fork of each <c>Parallel</c> block,
    /// in the order the edges first reach them.
    /// </summary>
    public IReadOnlyList<AgentTopologyPoint> Points { get; }

    /// <summary>
    /// Every edge, each once. An edge goes from a position or a point to a position, a point,
    /// <see cref="Completed"/>, or <see cref="Failed"/>.
    /// </summary>
    public IReadOnlyList<AgentTopologyEdge> Edges { get; }

    /// <summary>
    /// The groups that hold positions and points: each use of a fragment, each include of an agent class, and each
    /// loop, that holds one. A fragment of only a delay holds none, so it has no group.
    /// </summary>
    public IReadOnlyList<AgentTopologyGroup> Groups { get; }

    /// <summary>Whether <see cref="Edges"/> holds every edge a run can take, some of them, or none.</summary>
    public AgentEdgeCoverage EdgeCoverage { get; }

    /// <summary>
    /// Writes the topology as a Mermaid <c>stateDiagram-v2</c> chart. The chart starts with two comment lines:
    /// the agent's name and version, and its position ids. A position shows its id, a choice shows as a diamond,
    /// a fork as a bar, and a group as a box around its positions. Every label is escaped, so a condition's text
    /// never breaks the chart.
    /// </summary>
    /// <remarks>
    /// The chart is stable: the same graph always gives the same text, and reindenting a condition's code does not
    /// change it, because a label keeps each run of white space as one space. A reformat that moves a line break
    /// inside a condition, such as before <c>.Any(...)</c>, can change it. Check the chart in with your
    /// tests, so a pull request that changes the graph shows the change as a diagram. <c>AgentGraphManifest</c>
    /// in <c>BackWave.Testing</c> does that.
    /// </remarks>
    /// <returns>The chart, one line per statement, with <c>\n</c> line ends and a final line end.</returns>
    /// <example>
    /// <code>
    /// var chart = PressReleaseAgent.Definition.Topology.ToMermaid();
    /// // %% agent press-release, version 1
    /// // %% positions: write-draft, editor-review, escalate, publish, archive
    /// // stateDiagram-v2
    /// //     direction LR
    /// //     state "write-draft-loop (loop)" as write_draft_loop {
    /// //         state "write-draft" as write_draft
    /// //         ...
    /// //         write_draft_loop_until --> write_draft : again
    /// //     }
    /// //     ...
    /// //     [*] --> write_draft_loop
    /// //     ...
    /// </code>
    /// </example>
    public string ToMermaid() => TopologyChart.Write(this);

    /// <summary>The topology of a definition that routes in code: its positions in ordinal order and its start, with no edges.</summary>
    internal static AgentTopology Undeclared(string agent, int version, string start, IReadOnlyList<string> nodes)
        => new(agent, version, start, [.. nodes.Select(node => new AgentTopologyPosition { Id = node, Kind = AgentPositionKind.Node })], [], [], [],
            AgentEdgeCoverage.None);
}

/// <summary>One position of an agent: a node that runs in a slot of its own, by its id.</summary>
public sealed record AgentTopologyPosition
{
    /// <summary>The position's id, with the prefix of each fragment or include around it, as a run stores it.</summary>
    public required string Id { get; init; }

    /// <summary>What the position does.</summary>
    public required AgentPositionKind Kind { get; init; }

    /// <summary>
    /// The name of the type the position runs or waits for: the step, the join, the signal, the effect, the child
    /// agent, or the included agent class. Null for a routing position, and for a node of an agent that is not a graph.
    /// </summary>
    public string? TypeName { get; init; }

    /// <summary>The id of the innermost group that holds the position, or null when no group does.</summary>
    public string? Group { get; init; }
}

/// <summary>What a position of an agent does.</summary>
public enum AgentPositionKind
{
    /// <summary>Runs a step, then routes over the state it returns.</summary>
    Step,

    /// <summary>Runs the join of a <c>Parallel</c> block, once every branch has ended.</summary>
    Join,

    /// <summary>Waits for a signal, or for its timeout.</summary>
    Wait,

    /// <summary>Proposes a governed effect and waits for its outcome.</summary>
    Propose,

    /// <summary>Starts a child run and waits for it to end.</summary>
    Child,

    /// <summary>Runs no step, only its route: the <c>start</c> position of a graph that starts with a decision.</summary>
    Route,

    /// <summary>A node of an <see cref="AgentAttribute"/> class, whose own code picks the node after it.</summary>
    Node,
}

/// <summary>A point where a route decides or fans out, which is not a position and holds no slot.</summary>
public sealed record AgentTopologyPoint
{
    /// <summary>
    /// The point's id, such as <c>branch#1</c> or <c>parallel#1</c>, numbered in the order the chain is written,
    /// with the prefix of each fragment or include around it. The end of a loop is the loop's name and
    /// <c>#until</c>, such as <c>search-loop#until</c>. It holds <c>#</c>, which a position id cannot. A run never
    /// stores it, so a new number in a deploy moves no run.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>What the route does at the point.</summary>
    public required AgentPointKind Kind { get; init; }

    /// <summary>The id of the innermost group that holds the point, or null when no group does.</summary>
    public string? Group { get; init; }
}

/// <summary>What a route does at a point.</summary>
public enum AgentPointKind
{
    /// <summary>
    /// Takes one of its edges, the first whose condition holds: a <c>Branch</c>, or the end of a loop, which exits
    /// or goes back to the loop's first position.
    /// </summary>
    Choice,

    /// <summary>Takes every edge at once and runs each branch: a <c>Parallel</c> block.</summary>
    Fork,
}

/// <summary>One edge a run can take, from a position or a point to what follows it.</summary>
public sealed record AgentTopologyEdge
{
    /// <summary>The id of the position or point the edge leaves.</summary>
    public required string From { get; init; }

    /// <summary>
    /// The id of the position or point the edge enters, or <see cref="AgentTopology.Completed"/> or
    /// <see cref="AgentTopology.Failed"/> when it ends the run.
    /// </summary>
    public required string To { get; init; }

    /// <summary>
    /// When the run takes the edge, or null for the only way on. A branch arm's label is the text of its condition,
    /// with each run of white space as one space, or the label the arm was given. A wait's edges name the signal
    /// and the timeout, and a delay's edge names the delay.
    /// </summary>
    public string? Label { get; init; }
}

/// <summary>A group of positions and points: a use of a fragment, an include of an agent class, or a loop.</summary>
public sealed record AgentTopologyGroup
{
    /// <summary>
    /// The group's prefix, with the prefixes of the groups around it, so every position in it starts with it and a
    /// <c>/</c>. A loop adds no prefix: its id is the loop's name, with the prefix of each fragment or include
    /// around it, and its positions keep their ids.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>What made the group.</summary>
    public required AgentGroupKind Kind { get; init; }

    /// <summary>The name of the fragment, of the included agent class, or of the loop without a prefix.</summary>
    public required string Name { get; init; }

    /// <summary>The id of the group around this one, or null when none is.</summary>
    public string? Parent { get; init; }
}

/// <summary>What made a group of positions.</summary>
public enum AgentGroupKind
{
    /// <summary>A <c>Use</c> of an <see cref="AgentFragment{TState}"/>.</summary>
    Fragment,

    /// <summary>An <c>Include</c> of an <see cref="AgentAttribute"/> class.</summary>
    Include,

    /// <summary>
    /// A <c>Repeat</c> loop: its body, and the choice at its end, which exits the loop or goes back to its first
    /// position.
    /// </summary>
    Loop,
}

/// <summary>How many of an agent's edges its topology declares.</summary>
public enum AgentEdgeCoverage
{
    /// <summary>None: the agent routes in code, as an <see cref="AgentAttribute"/> class does.</summary>
    None,

    /// <summary>
    /// Some: a run can take an edge the topology does not list, such as one between the nodes of an included
    /// agent class.
    /// </summary>
    Partial,

    /// <summary>All: a run takes only the edges the topology lists.</summary>
    Complete,
}
