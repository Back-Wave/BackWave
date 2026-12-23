namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    /// <summary>
    /// End a fan-out branch: complete it with the committed state, which <see cref="Join"/> reads once every
    /// branch has ended.
    /// </summary>
    public sealed record BranchEnd(string Join) : GraphRoute<TState>
    {
        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor) => new NodeResult<TState>.Complete(committed);

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, Join, label)];
    }
}
