namespace BackWave.Pro.Agents;

internal sealed class ChildConstruct<TState, TAgent, TChildState>(
    string name, string construct, Func<TState, TChildState> start, Func<TState, ChildOutcome<TChildState>, TState> onEnd)
    : GraphConstruct<TState>
    where TAgent : IAgent<TChildState>
{
    public override string Name => "Child";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var id = graph.Qualify(name);
        var startChild = new GraphRoute<TState>.StartChild<TAgent, TChildState>(id, start);
        graph.Positions.Add(new GraphPosition<TState>(id, null, construct, next, Run)
        {
            Exits = [new("outcome", next)],
            Rename = $".Child<{typeof(TAgent).Name}, {typeof(TChildState).Name}>(..., name: \"...\")",
            ChildAgent = typeof(TAgent),
            Kind = AgentPositionKind.Child,
            TypeName = PositionIds.TypeName(typeof(TAgent)),
        });
        return new GraphRoute<TState>.To(id);

        ValueTask<NodeResult<TState>> Run(IServiceProvider services, TState state, AgentContext context)
            => ValueTask.FromResult(context.Child<TChildState>() is { } ended
                ? GraphRoutes.Fold(id, onEnd, state, ended, () => context.Child<TChildState>()!, next, context)
                : GraphRoutes.After(id, startChild, state, context));
    }
}
