namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    public sealed record StartChild<TAgent, TChildState>(string WakeAt, Func<TState, TChildState> Start) : GraphRoute<TState>
        where TAgent : IAgent<TChildState>
    {
        public override bool ReadsState => true;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
            => Start(committed.State) is { } start
                ? NodeResult<TState>.StartChild.Of<TAgent, TChildState>(start, new NodeResult<TState>.Continue(WakeAt, committed) { Cursor = cursor })
                : new NodeResult<TState>.Fail($"The child start of position '{WakeAt}' returned null. A child start returns the child's initial state.");

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, WakeAt, label)];

        public override string Subject(string position) => $"The child start of position '{position}'";
    }
}
