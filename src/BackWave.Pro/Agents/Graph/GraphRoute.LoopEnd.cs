namespace BackWave.Pro.Agents;

internal abstract partial record GraphRoute<TState>
{
    public sealed record LoopEnd(GraphLoop<TState> Loop, GraphRoute<TState> Exit) : GraphRoute<TState>
    {
        public override bool ReadsState => Loop.Until is not null || Exit.ReadsState;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
        {
            var pass = Math.Max(cursor.PassOf(Loop.Id), 1);
            return pass >= Loop.MaxIterations || Loop.Until?.Invoke(committed.State) == true
                ? Exit.Take(committed, cursor.Without(Loop.Id))
                : Loop.Again.Take(committed, cursor.With(Loop.Id, pass + 1));
        }

        public override IEnumerable<GraphEdge> Edges(string from, string? label) =>
        [
            new(from, Loop.EndPoint, label),
            .. Exit.Edges(Loop.EndPoint, Loop.ExitLabel),
            .. Loop.Again.Edges(Loop.EndPoint, "again"),
        ];

        public override string? NonPositionTarget => Loop.Every is { } every ? $"the Every({every}) of {Loop.Construct}" : Exit.NonPositionTarget;

        public override string Subject(string position) => $"The end of loop '{Loop.Id}' after position '{position}'";
    }
}
