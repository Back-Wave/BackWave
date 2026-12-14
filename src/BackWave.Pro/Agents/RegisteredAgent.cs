using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>What a node decided, with every new state already serialized.</summary>
internal abstract record NodeStep
{
    private NodeStep()
    {
    }

    /// <summary>The serialized states this step carries, each to be stored before the slot's output.</summary>
    public abstract IEnumerable<byte[]> States { get; }

    public sealed record Continue(string Next, byte[] State) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
    }

    public sealed record FanOut(IReadOnlyList<(string Name, string Node, byte[] State)> Branches, string Then, byte[] ThenState) : NodeStep
    {
        public override IEnumerable<byte[]> States => [.. Branches.Select(b => b.State), ThenState];
    }

    public sealed record Delay(DateTimeOffset Until, string Next, byte[] State) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
    }

    public sealed record Suspend(string WaitKey, DateTimeOffset? Deadline, byte[] State) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
    }

    public sealed record Complete(byte[] State) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
    }

    public sealed record Fail(string Reason) : NodeStep
    {
        public override IEnumerable<byte[]> States => [];
    }
}

/// <summary>How a fan-out branch ended: completed with the state at an address, failed, or skipped.</summary>
internal abstract record BranchResult
{
    private BranchResult()
    {
    }

    public sealed record Completed(StateAddress State) : BranchResult;

    public sealed record Failed(string Reason) : BranchResult;

    public sealed record Skipped : BranchResult;
}

/// <summary>An agent definition bound to the serializer of its state.</summary>
internal abstract class RegisteredAgent
{
    public abstract AgentDefinition Definition { get; }

    /// <summary>
    /// Runs <paramref name="node"/>, and reads <paramref name="clock"/> after it returns, so a delay or a
    /// timeout counts from the end of the node. A join node also receives each branch's result, with the
    /// state bytes of every completed branch. A woken node receives its signal or its timeout.
    /// </summary>
    public abstract ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, string node, ReadOnlyMemory<byte> state, AgentContext context, TimeProvider clock,
        IReadOnlyDictionary<string, (BranchResult Result, ReadOnlyMemory<byte> State)>? joined = null, AgentWake? wake = null);

    /// <summary>The serializer of <typeparamref name="TSignal"/> in this agent's context, or null when it does not list it.</summary>
    public abstract JsonTypeInfo<TSignal>? FindSignalTypeInfo<TSignal>()
        where TSignal : IAgentSignal;
}

internal sealed class RegisteredAgent<TState>(AgentDefinition<TState> definition, JsonTypeInfo<TState> state)
    : RegisteredAgent
{
    public override AgentDefinition Definition => definition;

    public byte[] Serialize(TState value) => JsonSerializer.SerializeToUtf8Bytes(value, state);

    public override JsonTypeInfo<TSignal>? FindSignalTypeInfo<TSignal>()
        => AgentJson.FindSignalTypeInfo<TSignal>(state.Options);

    public override async ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, string node, ReadOnlyMemory<byte> bytes, AgentContext context, TimeProvider clock,
        IReadOnlyDictionary<string, (BranchResult Result, ReadOnlyMemory<byte> State)>? joined = null, AgentWake? wake = null)
    {
        if (!definition.Nodes.TryGetValue(node, out var run))
        {
            throw new InvalidOperationException($"Agent '{definition.Name}' has no node named '{node}'.");
        }
        if (joined is not null)
        {
            context.JoinedBranches = joined.ToDictionary(b => b.Key, b => Outcome(b.Value.Result, b.Value.State), StringComparer.Ordinal);
        }
        context.Wake = wake;
        context.Json = state.Options;
        var input = JsonSerializer.Deserialize(bytes.Span, state)!;
        NodeResult<TState> result;
        try
        {
            result = await run(services, input, context).ConfigureAwait(false);
        }
        catch (InvalidFanOutException invalid)
        {
            return new NodeStep.Fail($"Node '{node}' returned an invalid fan-out. {invalid.Reason}");
        }
        return Lower(result, clock.GetUtcNow());
    }

    /// <summary>Lowers a node's result to a step, refusing a route to a node the agent does not have.</summary>
    internal NodeStep Lower(NodeResult<TState>? result, DateTimeOffset now) => result switch
    {
        NodeResult<TState>.Continue c => new NodeStep.Continue(Known(c.Node), Serialize(c.State)),
        NodeResult<TState>.FanOut f => new NodeStep.FanOut(
            [.. f.Branches.Select(b => (b.Key, Known(b.Value.Node), Serialize(b.Value.State)))], Known(f.Then.Node), Serialize(f.Then.State)),
        NodeResult<TState>.Delay d => new NodeStep.Delay(d.DueAt(now), Known(d.Then.Node), Serialize(d.Then.State)),
        NodeResult<TState>.Complete c => new NodeStep.Complete(Serialize(c.State)),
        NodeResult<TState>.Fail f => new NodeStep.Fail(f.Reason),
        NodeResult<TState>.Suspend s => new NodeStep.Suspend(s.WaitKey, s.DeadlineAt(now), Serialize(s.State)),
        NodeResult<TState>.StartChild => throw NotYet(
            "StartChild", "Child runs", "start a separate run with IAgentClient.StartAsync, which a node can take through its agent's constructor"),
        NodeResult<TState>.Effect => throw NotYet("Effect", "Governed effects", "call the service from the node"),
        null => throw new InvalidOperationException($"A node of agent '{definition.Name}' returned null."),
        _ => throw new InvalidOperationException($"Unknown node result {result.GetType().Name}."),
    };

    private string Known(string node) => definition.Nodes.ContainsKey(node)
        ? node
        : throw new InvalidOperationException($"A node of agent '{definition.Name}' routed to '{node}', which is not one of its nodes.");

    private BranchOutcome<TState> Outcome(BranchResult result, ReadOnlyMemory<byte> bytes) => result switch
    {
        BranchResult.Completed => new BranchOutcome<TState>.Completed(JsonSerializer.Deserialize(bytes.Span, state)!),
        BranchResult.Failed f => new BranchOutcome<TState>.Failed(f.Reason),
        BranchResult.Skipped => new BranchOutcome<TState>.Skipped(),
        _ => throw new InvalidOperationException($"Unknown branch result {result.GetType().Name}."),
    };

    private static NotSupportedException NotYet(string result, string feature, string meanwhile)
        => new($"NodeResult.{result} is not supported yet. {feature} come in a later release of BackWave Agents. Until then, {meanwhile}.");
}
