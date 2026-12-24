using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>What a node decided, with every new state already serialized, and the cursor of each route it commits.</summary>
internal abstract record NodeStep
{
    private NodeStep()
    {
    }

    /// <summary>The serialized states this step carries, each to be stored before the slot's output.</summary>
    public abstract IEnumerable<byte[]> States { get; }

    public sealed record Continue(string Next, byte[] State, RouteCursor Cursor) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
    }

    public sealed record FanOut(IReadOnlyList<(string Name, string Node, byte[] State)> Branches, string Then, byte[] ThenState, RouteCursor ThenCursor) : NodeStep
    {
        public override IEnumerable<byte[]> States => [.. Branches.Select(b => b.State), ThenState];
    }

    public sealed record Delay(DateTimeOffset Until, string Next, byte[] State, RouteCursor Cursor) : NodeStep
    {
        public TimeSpan? For { get; init; }

        public override IEnumerable<byte[]> States => [State];
    }

    /// <summary>A wait for a signal, after which the same node runs again with its state and the cursor it ran with.</summary>
    public sealed record Suspend(string WaitKey, DateTimeOffset? Deadline, byte[] State, RouteCursor Cursor) : NodeStep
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

        public bool Refused { get; init; }
    }

    /// <summary>
    /// A child run to start: its agent, its initial state, its scope attributes (the additions until
    /// <see cref="AgentRuns.Admit"/> extends the run's own with them), and the node to run after it with its state.
    /// </summary>
    public sealed record StartChild(string Definition, byte[] ChildState, ScopeAttributes Attributes, string Then, byte[] State, RouteCursor Cursor) : NodeStep
    {
        public override IEnumerable<byte[]> States => [ChildState, State];
    }

    /// <summary>A proposed governed effect: its name, its parameters, and the node to run after it with its state.</summary>
    public sealed record Effect(string Name, JsonElement Parameters, string Then, byte[] State, RouteCursor Cursor) : NodeStep
    {
        public override IEnumerable<byte[]> States => [State];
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

    /// <summary>The limits of each run.</summary>
    public AgentLimits Limits { get; set; } = new();

    /// <summary>The budgets each run gets for itself.</summary>
    public IReadOnlyList<RunBudget> RunBudgets { get; set; } = [];

    /// <summary>The agent's serializer options, which read and write its state, its signals, and its effects' results.</summary>
    public abstract JsonSerializerOptions Json { get; }

    /// <summary>The strict reading of its effects' parameters, over the same serializer context.</summary>
    public abstract JsonSerializerOptions StrictJson { get; }

    /// <summary>The type the agent keeps its state as.</summary>
    public abstract Type StateType { get; }

    /// <summary>
    /// Runs <paramref name="node"/>, and reads <paramref name="clock"/> after it returns, so a delay or a
    /// timeout counts from the end of the node. A join node also receives each branch's result, with the
    /// state bytes of every completed branch. A woken node receives its signal or its timeout. A child start
    /// finds its agent in the <see cref="AgentCatalog"/> of <paramref name="services"/>.
    /// </summary>
    public abstract ValueTask<NodeStep> RunNodeAsync(
        IServiceProvider services, string node, ReadOnlyMemory<byte> state, AgentContext context, TimeProvider clock,
        IReadOnlyDictionary<string, (BranchResult Result, ReadOnlyMemory<byte> State)>? joined = null, AgentWake? wake = null);

    /// <summary>The serializer of <typeparamref name="TSignal"/> in this agent's context, or null when it does not list it.</summary>
    public abstract JsonTypeInfo<TSignal>? FindSignalTypeInfo<TSignal>()
        where TSignal : IAgentSignal;
}

internal sealed class RegisteredAgent<TState>(AgentDefinition<TState> definition, JsonTypeInfo<TState> state, JsonSerializerOptions strict)
    : RegisteredAgent
{
    public override AgentDefinition Definition => definition;

    public override JsonSerializerOptions Json => state.Options;

    public override JsonSerializerOptions StrictJson => strict;

    public override Type StateType => typeof(TState);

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
        context.Catalog = services.GetService(typeof(AgentCatalog)) as AgentCatalog;
        context.Strict = strict;
        var input = JsonSerializer.Deserialize(bytes.Span, state)!;
        try
        {
            return Lower(await run(services, input, context).ConfigureAwait(false), clock.GetUtcNow(), context.Cursor, context.Catalog);
        }
        catch (InvalidNodeResultException invalid)
        {
            return new NodeStep.Fail($"Node '{node}' returned an invalid result. {invalid.Reason}");
        }
    }

    /// <summary>
    /// Lowers a node's result to a step, refusing a route to a node the agent does not have, and a child of an
    /// agent <paramref name="catalog"/> does not register. A suspend commits <paramref name="ranWith"/>.
    /// </summary>
    internal NodeStep Lower(NodeResult<TState>? result, DateTimeOffset now, RouteCursor ranWith, AgentCatalog? catalog = null) => result switch
    {
        NodeResult<TState>.Continue c => new NodeStep.Continue(Known(c.Node), c.Serialized ?? Serialize(c.State), c.Cursor),
        NodeResult<TState>.FanOut f => new NodeStep.FanOut(
            [.. f.Branches.Select(b => (b.Key, Known(b.Value.Node), Serialize(b.Value.State)))], Known(f.Then.Node), Serialize(f.Then.State), f.Then.Cursor),
        NodeResult<TState>.Delay d => new NodeStep.Delay(d.DueAt(now), Known(d.Then.Node), d.Then.Serialized ?? Serialize(d.Then.State), d.Then.Cursor)
        {
            For = d.For,
        },
        NodeResult<TState>.Complete c => new NodeStep.Complete(c.Serialized ?? Serialize(c.State)),
        NodeResult<TState>.Fail f => new NodeStep.Fail(f.Reason),
        NodeResult<TState>.Suspend s => new NodeStep.Suspend(s.WaitKey, s.DeadlineAt(now), Serialize(s.State), ranWith),
        NodeResult<TState>.Effect e => new NodeStep.Effect(e.Name, e.Parameters(strict), Known(e.Then.Node), e.Then.Serialized ?? Serialize(e.Then.State), e.Then.Cursor),
        NodeResult<TState>.StartChild c => ChildOf(c, catalog?.Find(c.Agent) ?? throw new InvalidNodeResultException(
            $"It starts a child run of {c.Agent.Name}, which is not a registered agent. Add it with UseAgents(a => a.Add<{c.Agent.Name}>(...)).")),
        null => throw new InvalidNodeResultException("A node returns a result, not null."),
        _ => throw new InvalidOperationException($"Unknown node result {result.GetType().Name}."),
    };

    private NodeStep.StartChild ChildOf(NodeResult<TState>.StartChild start, RegisteredAgent child)
        => new(child.Definition.Name, start.Serialize(child), start.Attributes, Known(start.Then.Node), start.Then.Serialized ?? Serialize(start.Then.State), start.Then.Cursor);

    private string Known(string node) => definition.Nodes.ContainsKey(node)
        ? node
        : throw new InvalidNodeResultException($"It routes to '{node}', which is not a node of agent '{definition.Name}'.");

    private BranchOutcome<TState> Outcome(BranchResult result, ReadOnlyMemory<byte> bytes) => result switch
    {
        BranchResult.Completed => new BranchOutcome<TState>.Completed(JsonSerializer.Deserialize(bytes.Span, state)!),
        BranchResult.Failed f => new BranchOutcome<TState>.Failed(f.Reason),
        BranchResult.Skipped => new BranchOutcome<TState>.Skipped(),
        _ => throw new InvalidOperationException($"Unknown branch result {result.GetType().Name}."),
    };
}
