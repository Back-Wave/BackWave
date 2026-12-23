namespace BackWave.Pro.Agents;

internal sealed class DelayConstruct<TState>(TimeSpan delay) : GraphConstruct<TState>
{
    private string Construct => $"Delay({delay})";

    public override string Name => "Delay";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        if (next.NonPositionTarget is { } other)
        {
            graph.CompileProblems.Add(
                $"{Construct} can be followed by {other}, but a delay must end at a position. Put a position, such as a Then<TStep>(), between the Delay and what follows.");
        }
        return new GraphRoute<TState>.Delay(delay, next);
    }

    public override void Check(List<string> problems)
    {
        if (delay < TimeSpan.Zero)
        {
            problems.Add($"{Construct} waits a negative time. A delay is zero or more.");
        }
    }
}
