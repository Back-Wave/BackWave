namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    /// <summary>
    /// Fan out: run each of <see cref="Branches"/> over the committed state, then <see cref="Join"/> once every
    /// branch has ended.
    /// </summary>
    public sealed record Fork(string Id, IReadOnlyList<string> Branches, string Join) : GraphRoute<TState>
    {
        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor) => new NodeResult<TState>.FanOut(
            Branches.Select(branch => (branch, new NodeResult<TState>.Continue(branch, committed) { Cursor = RouteCursor.Empty })),
            new NodeResult<TState>.Continue(Join, committed) { Cursor = cursor });

        public override IEnumerable<GraphEdge> Edges(string from, string? label) =>
            [new(from, Id, label), .. Branches.Select(branch => new GraphEdge(Id, branch, null))];

        public override string NonPositionTarget => "a Parallel block";
    }
}
