using System.Text.Json;

namespace BackWave.Pro.Agents;

internal static partial class GraphRoutes
{
    public static NodeResult<TState> Fold<TState, TValue>(
        string position, Func<TState, TValue, TState> fold, TState state, TValue value, Func<TValue> readAgain, GraphRoute<TState> route,
        AgentContext context)
        => (context.RunsRoutesTwice ? FoldTwice(position, fold, state, value, readAgain, context) : FoldOnce(position, fold, state, value))
            .Then(folded => After(position, route, folded, context));

    private static Folded<TState> FoldOnce<TState, TValue>(string position, Func<TState, TValue, TState> fold, TState state, TValue value)
    {
        TState folded;
        try
        {
            folded = fold(state, value);
        }
        catch (Exception e)
        {
            return new Folded<TState>.Failed(new(
                $"The fold of position '{position}' threw, and the run fails without a retry, because a fold reads only committed values. {e.GetType().Name}: {e.Message}"));
        }
        return folded is null
            ? new Folded<TState>.Failed(new($"The fold of position '{position}' returned null. A fold returns the new state."))
            : new Folded<TState>.Returned(folded);
    }

    private static Folded<TState> FoldTwice<TState, TValue>(
        string position, Func<TState, TValue, TState> fold, TState state, TValue value, Func<TValue> readAgain, AgentContext context)
    {
        // The slot read the state and the value fresh, so the first run takes them as a worker's one run does, and the
        // second takes a copy of the state made before the first run and the value read again from what the slot stored.
        // The first answer is written down before the second run, as in Route.
        var json = TypeInfo<TState>(context);
        var copy = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(state, json), json)!;
        var first = FoldOnce(position, fold, state, value);
        var firstAnswer = first.Answer(context);
        var second = FoldOnce(position, fold, copy, readAgain());
        return Disagreement($"The fold of '{position}'", firstAnswer, second.Answer(context)) is { } reason
            ? new Folded<TState>.Failed(new(reason))
            : first;
    }

    private abstract record Folded<TState>
    {
        private Folded()
        {
        }

        public abstract NodeResult<TState> Then(Func<TState, NodeResult<TState>> route);

        public abstract string Answer(AgentContext context);

        public sealed record Returned(TState State) : Folded<TState>
        {
            public override NodeResult<TState> Then(Func<TState, NodeResult<TState>> route) => route(State);

            public override string Answer(AgentContext context) => Text(null, State, context);
        }

        public sealed record Failed(NodeResult<TState>.Fail Fail) : Folded<TState>
        {
            public override NodeResult<TState> Then(Func<TState, NodeResult<TState>> route) => Fail;

            public override string Answer(AgentContext context) => GraphRoutes.Answer(Fail, context);
        }
    }
}
