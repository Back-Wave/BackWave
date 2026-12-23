namespace BackWave.Pro.Agents;

internal sealed class ProposeConstruct<TState, TEffect, TResult>(
    string name, string construct, Func<TState, TEffect> effect, Func<TState, EffectOutcome<TResult>, TState> onOutcome)
    : GraphConstruct<TState>
    where TEffect : class, IEffect<TResult>, IEffectContract
{
    public override string Name => "Propose";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var id = graph.Qualify(name);
        var propose = new GraphRoute<TState>.Propose<TEffect>(id, effect);
        graph.Positions.Add(new GraphPosition<TState>(id, null, construct, next, Run)
        {
            Exits = [new("outcome", next)],
            Rename = $".Propose<{typeof(TEffect).Name}, {typeof(TResult).Name}>(..., name: \"...\")",
            Kind = AgentPositionKind.Propose,
            TypeName = PositionIds.TypeName(typeof(TEffect)),
        });
        return new GraphRoute<TState>.To(id);

        ValueTask<NodeResult<TState>> Run(IServiceProvider services, TState state, AgentContext context)
            => ValueTask.FromResult(context.Outcome<TResult>() is { } outcome
                ? GraphRoutes.Fold(id, onOutcome, state, outcome, () => context.Outcome<TResult>()!, next, context)
                : GraphRoutes.After(id, propose, state, context));
    }
}
