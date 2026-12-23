namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    public sealed record Delay(TimeSpan For, GraphRoute<TState> Then) : GraphRoute<TState>
    {
        public override bool ReadsState => Then.ReadsState;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
            => Then.Take(committed, cursor) is NodeResult<TState>.Continue next
                ? new NodeResult<TState>.Delay(For, next)
                : throw new InvalidOperationException($"The route after a delay of {For} took no position.");

        public override IEnumerable<GraphEdge> Edges(string from, string? label)
            => Then.Edges(from, label is null ? $"delay {GraphRoutes.Describe(For)}" : $"{label}, delay {GraphRoutes.Describe(For)}");

        public override string NonPositionTarget => "another Delay";
    }
}
