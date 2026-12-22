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
/// An agent's definition: its stable name and version, the node a run starts at, and its nodes. The source
/// generator emits one for every <see cref="AgentAttribute"/> class as its static <c>Definition</c>, and
/// <see cref="AgentGraph{TState}.Build"/> returns one for a graph agent.
/// </summary>
public abstract class AgentDefinition
{
    private protected AgentDefinition(string name, int version, string startNode, IReadOnlyCollection<string> nodes, IReadOnlyList<string> capabilities)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (!nodes.Contains(startNode))
        {
            throw new ArgumentException($"Agent '{name}' has no node named '{startNode}' to start at.", nameof(startNode));
        }
        Name = name;
        Version = version;
        StartNode = startNode;
        Capabilities = [.. capabilities.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        NodeNames = [.. nodes.Order(StringComparer.Ordinal)];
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

    /// <summary>The type of the state every node takes.</summary>
    public abstract Type StateType { get; }

    internal IReadOnlyList<string> NodeNames { get; }

    /// <summary>The DI registrations of the steps of a graph agent, which <c>UseAgents</c> adds. Empty for an agent class.</summary>
    internal IReadOnlyList<Action<IServiceCollection>> Registrations { get; init; } = [];

    internal abstract RegisteredAgent Bind(JsonSerializerContext json);
}

/// <summary>An agent definition whose nodes take <typeparamref name="TState"/>.</summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public sealed class AgentDefinition<TState> : AgentDefinition
{
    /// <summary>Creates a definition. The source generator and <see cref="AgentGraph{TState}.Build"/> call this; you do not.</summary>
    /// <param name="name">The agent's stable identity in storage.</param>
    /// <param name="version">The definition version, 1 or more.</param>
    /// <param name="startNode">The name of the node a new run starts at; one of <paramref name="nodes"/>.</param>
    /// <param name="nodes">Every node, by name.</param>
    /// <param name="capabilities">The capabilities the agent declares, or null for none.</param>
    public AgentDefinition(
        string name, int version, string startNode, IReadOnlyDictionary<string, AgentNode<TState>> nodes, IReadOnlyList<string>? capabilities = null)
        : base(name, version, startNode, [.. nodes.Keys], capabilities ?? [])
        => Nodes = nodes;

    /// <summary>Every node, by name.</summary>
    public IReadOnlyDictionary<string, AgentNode<TState>> Nodes { get; }

    /// <inheritdoc/>
    public override Type StateType => typeof(TState);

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
