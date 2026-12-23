namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    public sealed record Propose<TEffect>(string WakeAt, Func<TState, TEffect> Effect) : GraphRoute<TState>
        where TEffect : class, IEffectContract
    {
        public override bool ReadsState => true;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
            => NodeResult<TState>.Effect.Propose(Effect(committed.State), new NodeResult<TState>.Continue(WakeAt, committed) { Cursor = cursor });

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, WakeAt, label)];

        public override string Subject(string position) => $"The effect of position '{position}'";
    }
}
