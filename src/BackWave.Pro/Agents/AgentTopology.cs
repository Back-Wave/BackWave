namespace BackWave.Pro.Agents;

/// <summary>
/// The shape of an agent, read from its definition: its positions, the position a run starts at, the labeled
/// edges a run can take, and the groups that hold positions. A tool or a dashboard draws the agent from it, and
/// <see cref="ToMermaid"/> writes it as a chart that GitHub and most doc sites show as a diagram.
/// </summary>
/// <remarks>
/// <para>
/// An agent written with <see cref="AgentGraph{TState}"/> declares every edge, except between the nodes of an
/// <see cref="AgentAttribute"/> class that it includes, because the class's own code picks its next node.
/// </para>
/// <para>
/// An <see cref="AgentAttribute"/> class routes in code, and the source generator reads its edges from that code.
/// Each node's edges are the results it returns: <c>Next.&lt;Node&gt;(state)</c>, <c>Complete(state)</c>,
/// <c>Fail(reason)</c>, <c>Delay(..., Next.&lt;Node&gt;(state))</c>, <c>Suspend.For&lt;TSignal&gt;(...)</c>, which
/// runs the same node again, <c>Effect(..., then: Next.&lt;Node&gt;)</c>, <c>StartChild&lt;TChild, TChildState&gt;(...,
/// then: Next.&lt;Node&gt;)</c>, and <c>FanOut(...)</c>, which forks at a point to each branch's node, and from
/// each branch's node to the join node. The generator reads a result in a <c>return</c>, an expression body, either
/// side of <c>?:</c>, and each arm of a <c>switch</c> expression. A result that a node builds any other way, such
/// as in a helper method, in a local variable, or from a service, makes the coverage
/// <see cref="AgentEdgeCoverage.Partial"/>. An exception a node throws is not an edge.
/// </para>
/// <para>
/// A branch's result ends the branch, not the run, so a node that runs only as a branch has no edges of its own,
/// only its edge to the join. The generator counts as a branch each node that a <c>FanOut(...)</c> it reads names as
/// a branch. A result it cannot read can be a fan-out, so in a class with such a result it also counts as a branch
/// each node that an unread <c>FanOut(...)</c> names as a branch, and each node whose read results only complete or
/// fail. The run starts at the start, at each node that a move maps to, at each node not counted as a branch, and at
/// the join that each unread <c>FanOut(...)</c> names. It then reaches each node that a reached node returns, and the join of each fan-out that a reached node returns. A
/// reached node keeps its own edges, even when it is also a branch; any other node counted as a branch does not. So a
/// node that a hidden fan-out starts but that can also return a result that does not end, such as <c>Next</c> or
/// <c>Suspend</c>, keeps its own edges, and so do the nodes the run reaches from it, though at run time that result
/// fails the branch.
/// </para>
/// <para>
/// The edges describe runs of this version. A run that an earlier version parked before a node goes on there as a
/// plain node, even when this version runs that node only as a branch, and the topology does not list the edges that
/// run then takes, unless a move maps to that node.
/// </para>
/// <para>
/// A definition built by hand has the edges it passes to the <see cref="AgentDefinition{TState}"/> constructor,
/// none by default. <see cref="EdgeCoverage"/> says whether a topology's edges are all of them, some, or none.
/// </para>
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
    /// in the order the edges first reach them. An <see cref="AgentAttribute"/> class has a fork for each
    /// <c>FanOut(...)</c> the generator reads that a node the run reaches returns, numbered in the order they are
    /// written. A fan-out that a branch returns never forks, so it has no fork, and the numbers can skip one.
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
    /// the agent's name and version, and its position ids. When <see cref="EdgeCoverage"/> is not
    /// <see cref="AgentEdgeCoverage.Complete"/>, the first comment line of the diagram says so, and why, so a checked-in
    /// chart shows that it can miss edges. A position shows its id, a choice shows as a diamond,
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

    internal static AgentTopology OfNodes(
        string agent, int version, string start, IReadOnlyList<string> nodes, IReadOnlyDictionary<string, string> moved,
        IReadOnlyList<AgentTopologyEdge> edges, IReadOnlyList<AgentTopologyPoint> points, AgentEdgeCoverage coverage)
    {
        const string edgesName = "edges", pointsName = "points", coverageName = "edgeCoverage";
        if (!Enum.IsDefined(coverage))
        {
            throw new ArgumentOutOfRangeException(coverageName, coverage, $"Agent '{agent}' has the edge coverage {(int)coverage}, which is not an AgentEdgeCoverage.");
        }
        if (coverage == AgentEdgeCoverage.None && (edges.Count > 0 || points.Count > 0))
        {
            throw new ArgumentException(
                $"Agent '{agent}' declares {edges.Count} edges and {points.Count} points with the coverage None. Pass Partial or Complete with them, or none.",
                coverageName);
        }
        var ids = new HashSet<string>(nodes, StringComparer.Ordinal);
        foreach (var point in points)
        {
            if (point is null || string.IsNullOrEmpty(point.Id) || point.Id is Completed or Failed || !ids.Add(point.Id))
            {
                throw new ArgumentException(
                    $"Agent '{agent}' has the point '{point?.Id}'. A point has an id of its own, such as fan-out#1, that no node, other point, or end has.",
                    pointsName);
            }
            if (point.Group is not null)
            {
                throw new ArgumentException($"Agent '{agent}' has the point '{point.Id}' in the group '{point.Group}', but its nodes have no groups. Leave Group null.", pointsName);
            }
        }
        foreach (var edge in edges)
        {
            if (edge is null)
            {
                throw new ArgumentException($"Agent '{agent}' has a null edge.", edgesName);
            }
            if (!ids.Contains(edge.From))
            {
                throw new ArgumentException($"Agent '{agent}' has the edge {edge.From} -> {edge.To}, which leaves no node or point of the agent.", edgesName);
            }
            if (edge.To is not (Completed or Failed) && !ids.Contains(edge.To))
            {
                throw new ArgumentException(
                    edge.To is not null && moved.TryGetValue(edge.To, out var current)
                        ? $"Agent '{agent}' has the edge {edge.From} -> {edge.To}, but '{edge.To}' moved to '{current}'. An edge enters '{current}' itself."
                        : $"Agent '{agent}' has the edge {edge.From} -> {edge.To}, which enters no node or point of the agent, and neither Completed nor Failed.",
                    edgesName);
            }
        }
        return new(agent, version, start, [.. nodes.Select(node => new AgentTopologyPosition { Id = node, Kind = AgentPositionKind.Node })], [.. points],
            [.. edges.Distinct()], [], coverage);
    }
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
    /// The point's id, such as <c>branch#1</c>, <c>parallel#1</c>, or, in an <see cref="AgentAttribute"/> class,
    /// <c>fan-out#1</c>, numbered in the order the chain or the class is written, with the prefix of each fragment
    /// or include around it. The end of a loop is the loop's name and <c>#until</c>, such as
    /// <c>search-loop#until</c>. It holds <c>#</c>, which a position id cannot. A run never stores it, so a new
    /// number in a deploy moves no run.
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
    /// and the timeout, and a delay's edge names the delay. In an <see cref="AgentAttribute"/> class, an effect's
    /// edge names the effect, as <c>propose IssueRefund</c>, a child start's edge names the child agent, as
    /// <c>child ResearchAgent</c>, and a fork's edge names the branch. A class's label holds what the node's code
    /// writes at the call: a span written as <c>TimeSpan.FromMinutes(90)</c> reads <c>delay 90 minutes</c>, a span
    /// computed at run time reads <c>delay</c>, and an effect passed in a variable or as a <c>Proposal</c> reads
    /// <c>propose</c>.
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
    /// <summary>None: the agent routes in code that declares no edges, as a definition built by hand does by default.</summary>
    None,

    /// <summary>
    /// Some: a run can take an edge the topology does not list. A graph has it when it includes an agent class, whose
    /// nodes route in code, and each edge it lists is one a run can take. An agent class has it when a node builds a
    /// result the source generator does not read, such as in a helper method, in a local variable, or from a service.
    /// Each edge it lists is one the class's code returns, so some edges are missing. An edge from a node that a
    /// fan-out the generator cannot see starts, and that also returns a result that does not end, can be one no run
    /// takes, since that result fails the branch.
    /// </summary>
    Partial,

    /// <summary>
    /// All: a run that starts on this version takes only the edges the topology lists, besides failing on an
    /// exception a node throws, which is not an edge.
    /// </summary>
    Complete,
}
