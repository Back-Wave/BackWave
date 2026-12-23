namespace BackWave.Pro.Agents;

internal static partial class GraphRoutes
{
    public static NodeResult<TState> Fold<TState, TValue>(
        string position, Func<TState, TValue, TState> fold, TState state, TValue value, GraphRoute<TState> route, AgentContext context)
    {
        TState folded;
        try
        {
            folded = fold(state, value);
        }
        catch (Exception e)
        {
            return new NodeResult<TState>.Fail(
                $"The fold of position '{position}' threw, and the run fails without a retry, because a fold reads only committed values. {e.GetType().Name}: {e.Message}");
        }
        return folded is null
            ? new NodeResult<TState>.Fail($"The fold of position '{position}' returned null. A fold returns the new state.")
            : After(position, route, folded, context);
    }
}
