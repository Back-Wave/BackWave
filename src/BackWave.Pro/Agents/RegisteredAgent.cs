using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>What a node decided, with any new state already serialized.</summary>
internal abstract record NodeStep
{
    private NodeStep()
    {
    }

    public sealed record Continue(string Next, byte[] State) : NodeStep;

    public sealed record Complete(byte[] State) : NodeStep;

    public sealed record Fail(string Reason) : NodeStep;
}

/// <summary>An agent definition bound to the serializer of its state.</summary>
internal abstract class RegisteredAgent
{
    public abstract AgentDefinition Definition { get; }

    public abstract ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, string node, ReadOnlyMemory<byte> state, AgentContext context);
}

internal sealed class RegisteredAgent<TState>(AgentDefinition<TState> definition, JsonTypeInfo<TState> state)
    : RegisteredAgent
{
    public override AgentDefinition Definition => definition;

    public byte[] Serialize(TState value) => JsonSerializer.SerializeToUtf8Bytes(value, state);

    public override async ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, string node, ReadOnlyMemory<byte> bytes, AgentContext context)
    {
        if (!definition.Nodes.TryGetValue(node, out var run))
        {
            throw new InvalidOperationException($"Agent '{definition.Name}' has no node named '{node}'.");
        }
        var input = JsonSerializer.Deserialize(bytes.Span, state)!;
        var result = await run(services, input, context).ConfigureAwait(false);
        return Lower(result);
    }

    /// <summary>Lowers a node's result to a step, refusing a route to a node the agent does not have.</summary>
    internal NodeStep Lower(NodeResult<TState>? result) => result switch
    {
        NodeResult<TState>.Continue c when !definition.Nodes.ContainsKey(c.Node)
            => throw new InvalidOperationException(
                $"A node of agent '{definition.Name}' continued to '{c.Node}', which is not one of its nodes."),
        NodeResult<TState>.Continue c => new NodeStep.Continue(c.Node, Serialize(c.State)),
        NodeResult<TState>.Complete c => new NodeStep.Complete(Serialize(c.State)),
        NodeResult<TState>.Fail f => new NodeStep.Fail(f.Reason),
        NodeResult<TState>.FanOut => throw NotYet("FanOut", "0322"),
        NodeResult<TState>.Delay => throw NotYet("Delay", "0322"),
        NodeResult<TState>.Suspend => throw NotYet("Suspend", "0323"),
        NodeResult<TState>.StartChild => throw NotYet("StartChild", "0332"),
        NodeResult<TState>.Effect => throw NotYet("Effect", "0328"),
        null => throw new InvalidOperationException($"A node of agent '{definition.Name}' returned null."),
        _ => throw new InvalidOperationException($"Unknown node result {result.GetType().Name}."),
    };

    private static NotSupportedException NotYet(string result, string issue)
        => new($"NodeResult.{result} is not supported yet. Issue {issue} adds it.");
}
