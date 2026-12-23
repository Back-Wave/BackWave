namespace BackWave.Pro.Agents;

/// <summary><c>Use(fragment, name)</c>: the fragment's chain, inlined under the prefix <paramref name="name"/>.</summary>
internal sealed class UseConstruct<TState>(AgentFragment<TState> fragment, string name, string construct) : GraphConstruct<TState>
{
    public override string Name => "Use";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
        => graph.Scoped(name, construct, AgentGroupKind.Fragment, fragment.Name, () => graph.Sequence(fragment.Constructs, next));

    public override void Check(List<string> problems)
    {
        var found = new List<string>();
        if (!PositionIds.IsValid(name))
        {
            found.Add($"The name '{name}' of {construct} is not valid. {PositionIds.Rule} Pass a valid one: .Use(fragment, name: \"...\").");
        }
        if (fragment.Constructs.Count == 0)
        {
            found.Add($"Fragment '{fragment.Name}' has no steps. Add one with Then<TStep>().");
        }
        var inner = new List<string>();
        foreach (var part in fragment.Constructs)
        {
            part.Check(inner);
        }
        found.AddRange(inner.Select(problem => $"In fragment '{fragment.Name}': {problem}"));
        problems.AddRange(found.Where(problem => !problems.Contains(problem)));
    }
}
