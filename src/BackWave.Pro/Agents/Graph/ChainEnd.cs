namespace BackWave.Pro.Agents;

internal sealed class ChainEnd<TState>(IReadOnlyList<GraphConstruct<TState>> constructs)
{
    public GraphRoute<TState>? EndingRoute { get; private set; }

    public bool AddedAfterEnd { get; private set; }

    public void Adding() => AddedAfterEnd |= EndingRoute is not null;

    public void Complete() => Ends(GraphRoute<TState>.End);

    public void Fail(Func<TState, string> reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        Ends(new GraphRoute<TState>.Fail(reason));
    }

    public GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph) => graph.Sequence(constructs, EndingRoute ?? next);

    public void Check(string chainText, string kindText, List<string> problems)
    {
        if (constructs.Count == 0 && EndingRoute is null)
        {
            problems.Add($"{chainText} is empty. Add a step to it, or end it with Complete() or Fail(...).");
        }
        if (AddedAfterEnd)
        {
            problems.Add($"{chainText} has a step or a second end after its Complete() or Fail(...). Nothing after the end of {kindText} runs.");
        }
    }

    private void Ends(GraphRoute<TState> end)
    {
        AddedAfterEnd |= EndingRoute is not null;
        EndingRoute = end;
    }
}
