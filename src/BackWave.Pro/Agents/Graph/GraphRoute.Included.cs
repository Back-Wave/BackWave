namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    /// <summary>The positions the route can reach with no declared edge: none, except after an included node.</summary>
    public virtual IReadOnlyList<string> Undeclared => [];

    /// <summary>
    /// The route after a node of an included agent class. The node's own code picks the next node among
    /// <see cref="Nodes"/>, the positions of the include, so the graph declares no edge between them. When the node
    /// completes, the run takes <see cref="Then"/>, the route after the include.
    /// </summary>
    public sealed record Included(IReadOnlyList<string> Nodes, GraphRoute<TState> Then) : GraphRoute<TState>
    {
        public override bool ReadsState => Then.ReadsState;

        public override IReadOnlyList<string> Undeclared => Nodes;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor) => Then.Take(committed, cursor);

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => Then.Edges(from, label);

        public override string Subject(string at) => Then.Subject(at);
    }
}
