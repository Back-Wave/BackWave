using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Agents;

/// <summary>
/// An agent class: a class with a static <see cref="Definition"/>. The source generator adds this interface,
/// and the definition, to every <see cref="AgentAttribute"/> class. A graph agent implements
/// <see cref="IAgent{TState}"/> by hand, with a <see cref="Definition"/> that <see cref="AgentGraph{TState}.Build"/> returns.
/// </summary>
/// <example>
/// <code>
/// public sealed class ResearchAgent : IAgent&lt;ResearchState&gt;
/// {
///     public static AgentDefinition Definition { get; } = AgentGraph&lt;ResearchState&gt;
///         .Create("research")
///         .Then&lt;PlanNode&gt;()
///         .Then&lt;SearchNode&gt;()
///         .Build();
/// }
/// </code>
/// </example>
public interface IAgent
{
    /// <summary>The agent's definition: its name, version, start node, and nodes.</summary>
    static abstract AgentDefinition Definition { get; }
}

/// <summary>An agent class whose nodes take <typeparamref name="TState"/>.</summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public interface IAgent<TState> : IAgent;

/// <summary>Runs one node of an agent: resolves the agent from <paramref name="services"/> and calls the node method.</summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
/// <param name="services">The service provider of the running attempt.</param>
/// <param name="state">The state the node receives.</param>
/// <param name="context">The node's execution context.</param>
/// <returns>What the node decided.</returns>
public delegate ValueTask<NodeResult<TState>> AgentNode<TState>(IServiceProvider services, TState state, AgentContext context);

/// <summary>
/// An agent's definition: its stable name and version, the node a run starts at, its nodes, and its moves. The
/// source generator emits one for every <see cref="AgentAttribute"/> class as its static <c>Definition</c>, and
/// <see cref="AgentGraph{TState}.Build"/> returns one for a graph agent.
/// </summary>
public abstract class AgentDefinition
{
    private protected AgentDefinition(
        string name, int version, string startNode, IReadOnlyCollection<string> nodes, IReadOnlyList<string> capabilities,
        IReadOnlyDictionary<string, string> moved, IReadOnlyList<AgentTopologyEdge> edges, IReadOnlyList<AgentTopologyPoint> points,
        AgentEdgeCoverage edgeCoverage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (!nodes.Contains(startNode))
        {
            throw new ArgumentException($"Agent '{name}' has no node named '{startNode}' to start at.", nameof(startNode));
        }
        foreach (var (from, to) in moved)
        {
            if (nodes.Contains(from))
            {
                throw new ArgumentException(
                    $"Agent '{name}' moves '{from}' to '{to}', but '{from}' is a node of the agent. A move maps only a name the agent no longer has.",
                    nameof(moved));
            }
            if (!nodes.Contains(to))
            {
                throw new ArgumentException(
                    $"Agent '{name}' moves '{from}' to '{to}', which is not a node of the agent. A move maps to a node the agent has.", nameof(moved));
            }
        }
        Name = name;
        Version = version;
        StartNode = startNode;
        Capabilities = [.. capabilities.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        NodeNames = [.. nodes.Order(StringComparer.Ordinal)];
        Moved = new Dictionary<string, string>(moved, StringComparer.Ordinal);
        Topology = AgentTopology.OfNodes(name, version, startNode, NodeNames, Moved, edges, points, edgeCoverage);
    }

    /// <summary>The agent's stable identity in storage.</summary>
    public string Name { get; }

    /// <summary>The definition version every new run records.</summary>
    public int Version { get; }

    /// <summary>The node a new run starts at.</summary>
    public string StartNode { get; }

    /// <summary>
    /// The capabilities the agent declares, sorted: the most its runs may use. A run records them at its start,
    /// and an effect that requires another capability is denied.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; }

    /// <summary>
    /// The agent's moves: each maps a node name that an earlier version had to the node that replaces it. A run
    /// that an earlier version left at, or routed to, a moved name goes on at the node it maps to. Empty when the
    /// agent declares no move.
    /// </summary>
    public IReadOnlyDictionary<string, string> Moved { get; }

    /// <summary>The type of the state every node takes.</summary>
    public abstract Type StateType { get; }

    /// <summary>
    /// The agent's shape: its positions, its start, and the edges and groups it declares. A graph agent declares
    /// every edge, except between the nodes of an agent class it includes. An agent class routes in code, and the
    /// source generator reads the edges from that code: its topology has its nodes, its start, and each edge the
    /// nodes' results name, with <see cref="AgentTopology.EdgeCoverage"/> saying whether that is every edge.
    /// <see cref="AgentTopology.ToMermaid"/> writes it as a chart.
    /// </summary>
    /// <example>
    /// <code>
    /// var topology = PressReleaseAgent.Definition.Topology;
    /// foreach (var edge in topology.Edges)
    /// {
    ///     Console.WriteLine($"{edge.From} -&gt; {edge.To} {edge.Label}");
    /// }
    /// File.WriteAllText("press-release.mmd", topology.ToMermaid());
    /// </code>
    /// </example>
    public AgentTopology Topology { get; internal init; }

    internal IReadOnlyList<string> NodeNames { get; }

    /// <summary>The DI registrations of the steps of a graph agent, which <c>UseAgents</c> adds. Empty for an agent class.</summary>
    internal IReadOnlyList<Action<IServiceCollection>> Registrations { get; init; } = [];

    /// <summary>
    /// The policies of a graph agent's <see cref="AgentGraph{TState}.RequireApproval{TEffect}"/> calls, which <c>Add&lt;TAgent&gt;</c>
    /// registers scoped to the agent. Empty for an agent class.
    /// </summary>
    internal IReadOnlyList<EffectPolicy> Policies { get; init; } = [];

    /// <summary>True for a definition that <see cref="AgentGraph{TState}.Build"/> returned, so a refusal names the graph's fix.</summary>
    internal bool IsGraph { get; init; }

    internal IReadOnlyList<(string Position, Type Agent)> Children { get; init; } = [];

    /// <summary>Every node name, in the order the <c>Nodes</c> dictionary enumerates its keys.</summary>
    internal abstract IEnumerable<string> DeclaredNodeNames { get; }

    /// <summary>The node that <paramref name="node"/> names in this definition: the node itself, or the node a move maps it to. Null for neither.</summary>
    internal abstract string? Locate(string node);

    internal abstract RegisteredAgent Bind(JsonSerializerContext json);
}

/// <summary>An agent definition whose nodes take <typeparamref name="TState"/>.</summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public sealed class AgentDefinition<TState> : AgentDefinition
{
    /// <summary>
    /// Creates a definition. The source generator calls this for each <see cref="AgentAttribute"/> class, with the
    /// edges it reads from the class. Call it yourself only for a definition you build by hand.
    /// </summary>
    /// <param name="name">The agent's stable identity in storage.</param>
    /// <param name="version">The definition version, 1 or more.</param>
    /// <param name="startNode">The name of the node a new run starts at; one of <paramref name="nodes"/>.</param>
    /// <param name="nodes">Every node, by name.</param>
    /// <param name="capabilities">The capabilities the agent declares, or null for none.</param>
    /// <param name="moved">
    /// The agent's moves, or null for none: each maps a node name an earlier version had to the node of
    /// <paramref name="nodes"/> that replaces it.
    /// </param>
    /// <param name="edges">
    /// The edges the nodes' code can take, for <see cref="AgentDefinition.Topology"/>, or null for none. Each edge
    /// leaves a node or a point and enters a node, a point, <see cref="AgentTopology.Completed"/>, or
    /// <see cref="AgentTopology.Failed"/>. A moved name is not a node, so no edge names one.
    /// </param>
    /// <param name="points">The points of <paramref name="edges"/>, each fan-out's fork, or null for none.</param>
    /// <param name="edgeCoverage">
    /// Whether <paramref name="edges"/> holds every edge the nodes can take (<see cref="AgentEdgeCoverage.Complete"/>)
    /// or some of them (<see cref="AgentEdgeCoverage.Partial"/>). <see cref="AgentEdgeCoverage.None"/>, the default,
    /// goes with no edges and no points.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or white space, <paramref name="startNode"/> is not one of <paramref name="nodes"/>, or a
    /// move of <paramref name="moved"/> maps a name that is one of <paramref name="nodes"/>, or maps to a name that is not one.
    /// Or <paramref name="edgeCoverage"/> is <see cref="AgentEdgeCoverage.None"/> with an edge or a point; a point is null,
    /// has no id, has a group, or has the id of a node, of another point, or of an end; or an edge is null, leaves no
    /// node or point, or enters no node, point, or end.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="version"/> is less than 1, or <paramref name="edgeCoverage"/> is not a value of <see cref="AgentEdgeCoverage"/>.
    /// </exception>
    public AgentDefinition(
        string name, int version, string startNode, IReadOnlyDictionary<string, AgentNode<TState>> nodes, IReadOnlyList<string>? capabilities = null,
        IReadOnlyDictionary<string, string>? moved = null, IReadOnlyList<AgentTopologyEdge>? edges = null, IReadOnlyList<AgentTopologyPoint>? points = null,
        AgentEdgeCoverage edgeCoverage = AgentEdgeCoverage.None)
        : base(name, version, startNode, [.. nodes.Keys], capabilities ?? [], moved ?? new Dictionary<string, string>(), edges ?? [], points ?? [], edgeCoverage)
        => Nodes = nodes;

    /// <summary>Creates a definition with no moves. The source generator calls this for an agent that declares no move, and <see cref="AgentGraph{TState}.Build"/> calls it for a graph.</summary>
    /// <param name="name">The agent's stable identity in storage.</param>
    /// <param name="version">The definition version, 1 or more.</param>
    /// <param name="startNode">The name of the node a new run starts at; one of <paramref name="nodes"/>.</param>
    /// <param name="nodes">Every node, by name.</param>
    /// <param name="capabilities">The capabilities the agent declares, or null for none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or white space, or <paramref name="startNode"/> is not one of <paramref name="nodes"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is less than 1.</exception>
    public AgentDefinition(
        string name, int version, string startNode, IReadOnlyDictionary<string, AgentNode<TState>> nodes, IReadOnlyList<string>? capabilities)
        : this(name, version, startNode, nodes, capabilities, moved: null)
    {
    }

    /// <summary>Every node, by name.</summary>
    public IReadOnlyDictionary<string, AgentNode<TState>> Nodes { get; }

    /// <inheritdoc/>
    public override Type StateType => typeof(TState);

    internal override IEnumerable<string> DeclaredNodeNames => Nodes.Keys;

    internal override string? Locate(string node) => Nodes.ContainsKey(node) ? node : Moved.GetValueOrDefault(node);

    internal override RegisteredAgent Bind(JsonSerializerContext json)
    {
        if (json.GetTypeInfo(typeof(TState)) is not JsonTypeInfo<TState> typeInfo)
        {
            throw new InvalidOperationException(
                $"Agent '{Name}' keeps its state as {typeof(TState).Name}, but the JsonSerializerContext " +
                $"{json.GetType().Name} does not list it. Add [JsonSerializable(typeof({typeof(TState).Name}))] to it.");
        }
        return new RegisteredAgent<TState>(this, typeInfo, StrictJson.For(json));
    }
}
