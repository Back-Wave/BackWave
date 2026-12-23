using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>
/// The state a route reads, and the bytes the slot commits for it. <see cref="Bytes"/> is null when the slot
/// serializes <see cref="State"/> itself: the route reads no state, or <see cref="State"/> is the run's input,
/// which was just deserialized from the stored bytes.
/// </summary>
internal readonly record struct Committed<TState>(TState State, byte[]? Bytes);

/// <summary>
/// The decision a graph makes after a position, as data: run a position, end the run, or choose by the state.
/// The lowering takes it, and the edges of the graph are read from it, so the two cannot disagree.
/// </summary>
internal abstract record GraphRoute<TState>
{
    private GraphRoute()
    {
    }

    /// <summary>The route that completes the run with the committed state.</summary>
    public static readonly GraphRoute<TState> End = new Complete();

    /// <summary>True when taking the route reads the state, so it must read a fresh copy of the committed bytes.</summary>
    public virtual bool ReadsState => false;

    /// <summary>Run <see cref="Position"/> next.</summary>
    public sealed record To(string Position) : GraphRoute<TState>;

    /// <summary>End the run as completed.</summary>
    public sealed record Complete : GraphRoute<TState>;

    /// <summary>End the run as failed, for the reason the state gives.</summary>
    public sealed record Fail(Func<TState, string> Reason) : GraphRoute<TState>
    {
        public override bool ReadsState => true;
    }

    /// <summary>
    /// Take the first arm whose condition holds, or <see cref="Otherwise"/> when none does. <see cref="Id"/> names
    /// the choice point in the graph's edges.
    /// </summary>
    public sealed record Choice(string Id, IReadOnlyList<Arm> Arms, GraphRoute<TState> Otherwise) : GraphRoute<TState>
    {
        public override bool ReadsState => true;
    }

    /// <summary>One arm of a <see cref="Choice"/>.</summary>
    public sealed record Arm(Func<TState, bool> Condition, string Label, GraphRoute<TState> Then);
}

/// <summary>One labeled edge of a graph, from a position or a choice point to what follows it.</summary>
internal sealed record GraphEdge(string From, string To, string? Label);

/// <summary>Takes a graph's routes over committed state, and reads their edges.</summary>
internal static class GraphRoutes
{
    // Ids that are not positions. Each holds a character a position id cannot, so none collides with one.
    public const string Completed = "[complete]";
    public const string Failed = "[fail]";

    /// <summary>The node result <paramref name="route"/> decides for <paramref name="committed"/>.</summary>
    public static NodeResult<TState> Take<TState>(GraphRoute<TState> route, Committed<TState> committed)
    {
        while (route is GraphRoute<TState>.Choice choice)
        {
            route = Chosen(choice, committed.State);
        }
        return route switch
        {
            GraphRoute<TState>.To to => new NodeResult<TState>.Continue(to.Position, committed),
            GraphRoute<TState>.Complete => new NodeResult<TState>.Complete(committed),
            GraphRoute<TState>.Fail fail => new NodeResult<TState>.Fail(fail.Reason(committed.State)),
            _ => throw new InvalidOperationException($"Unknown graph route {route.GetType().Name}."),
        };
    }

    /// <summary>
    /// Routes after the step at <paramref name="position"/> returned <paramref name="state"/>. A route that reads
    /// the state reads a copy deserialized from the bytes the slot commits, so a member the serializer skips
    /// reads as stored.
    /// </summary>
    public static NodeResult<TState> After<TState>(string position, GraphRoute<TState> route, TState state, AgentContext context)
    {
        if (!route.ReadsState)
        {
            return Take(route, new Committed<TState>(state, null));
        }
        var json = TypeInfo<TState>(context);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, json);
        return Route(position, route, new Committed<TState>(JsonSerializer.Deserialize(bytes, json)!, bytes));
    }

    /// <summary>
    /// Takes <paramref name="route"/> over <paramref name="committed"/>. A route that throws fails the run at once:
    /// a condition reads only the committed state, and a retry does not change it.
    /// </summary>
    public static NodeResult<TState> Route<TState>(string position, GraphRoute<TState> route, Committed<TState> committed)
    {
        try
        {
            return Take(route, committed);
        }
        catch (Exception e)
        {
            return new NodeResult<TState>.Fail(
                $"The route after position '{position}' threw, and the run fails without a retry, because a route reads only the committed state. {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>The edges from <paramref name="from"/> that <paramref name="route"/> can take, with a choice point as a node of its own.</summary>
    public static IEnumerable<GraphEdge> Edges<TState>(string from, GraphRoute<TState> route, string? label = null) => route switch
    {
        GraphRoute<TState>.To to => [new(from, to.Position, label)],
        GraphRoute<TState>.Complete => [new(from, Completed, label)],
        GraphRoute<TState>.Fail => [new(from, Failed, label)],
        GraphRoute<TState>.Choice choice =>
        [
            new(from, choice.Id, label),
            .. choice.Arms.SelectMany(arm => Edges(choice.Id, arm.Then, arm.Label)),
            .. Edges(choice.Id, choice.Otherwise, "otherwise"),
        ],
        _ => throw new InvalidOperationException($"Unknown graph route {route.GetType().Name}."),
    };

    private static GraphRoute<TState> Chosen<TState>(GraphRoute<TState>.Choice choice, TState state)
    {
        foreach (var arm in choice.Arms)
        {
            if (arm.Condition(state))
            {
                return arm.Then;
            }
        }
        return choice.Otherwise;
    }

    private static JsonTypeInfo<TState> TypeInfo<TState>(AgentContext context)
        => (JsonTypeInfo<TState>)context.Json!.GetTypeInfo(typeof(TState));
}
