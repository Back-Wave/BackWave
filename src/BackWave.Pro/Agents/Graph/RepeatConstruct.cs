namespace BackWave.Pro.Agents;

internal sealed class RepeatConstruct<TState>(AgentLoop<TState> body, string? name) : GraphConstruct<TState>
{
    private string Construct => name is null ? "Repeat(...)" : $"Repeat(..., name: \"{name}\")";

    public override string Name => "Repeat";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var loop = new GraphLoop<TState>(Construct, name is not null, body.Condition, body.ConditionLabel, body.Passes ?? 1, body.Interval);
        if (body.Constructs.Count == 0)
        {
            Refuse(loop, graph);
            return next;
        }
        var entry = graph.Grouped(loop.Group, () => graph.Sequence(body.Constructs, new GraphRoute<TState>.LoopEnd(loop, next)));
        if (entry is not GraphRoute<TState>.To first)
        {
            if (body.Constructs[0] is BranchConstruct<TState> or ParallelConstruct<TState> or DelayConstruct<TState> or UseConstruct<TState>)
            {
                var leading = body.Constructs[0].Name;
                graph.CompileProblems.Add($"The body of {Construct} starts with {leading}, not a position, and a loop goes back to its first position " +
                    $"on each pass. Add a step before the {leading}, such as Then<TStep>().");
            }
            Refuse(loop, graph);
            return entry;
        }
        var id = graph.Qualify(name ?? $"{first.Position[(first.Position.LastIndexOf(PositionIds.Separator) + 1)..]}-loop");
        loop.Close(id, body.Interval is { } interval ? new GraphRoute<TState>.Delay(interval, first) : first);
        graph.Loops.Add(loop);
        graph.CompileProblems.AddRange(Problems($"Loop '{id}'"));
        return first;
    }

    private void Refuse(GraphLoop<TState> loop, GraphCompilation<TState> graph)
    {
        graph.CompileProblems.AddRange(Problems(Construct));
        if (name is not null)
        {
            loop.Close(graph.Qualify(name), GraphRoute<TState>.End);
            graph.Loops.Add(loop);
        }
    }

    public override void Check(List<string> problems)
    {
        if (body.Constructs.Count == 0)
        {
            problems.Add($"{Construct} has an empty body. Add a step to it, such as Then<TStep>().");
        }
        foreach (var construct in body.Constructs)
        {
            construct.Check(problems);
        }
    }

    private IEnumerable<string> Problems(string loop)
    {
        if (body.Passes is not { } passes)
        {
            yield return $"{loop} has no MaxIterations(...), so a loop whose Until never holds ends only at a run limit, which fails the run. " +
                "Add one, such as .MaxIterations(10).";
        }
        else if (passes < 1)
        {
            yield return $"{loop} has MaxIterations({passes}). A loop runs at least one pass, so its cap is 1 or more.";
        }
        if (body.Interval <= TimeSpan.Zero)
        {
            yield return $"{loop} has Every({body.Interval}). The wait between passes is more than zero. To start each pass at once, remove Every.";
        }
        foreach (var setting in body.SetTwice)
        {
            yield return $"{loop} calls {setting} twice. Keep one.";
        }
        foreach (var late in body.StepsAfterSettings)
        {
            yield return $"{loop} has {late}. Put Until, MaxIterations, and Every after the body's steps, because the loop tests its exit after the whole body.";
        }
    }
}

internal sealed class GraphLoop<TState>(string construct, bool named, Func<TState, bool>? until, string untilLabel, int maxIterations, TimeSpan? every)
{
    public string Construct => construct;

    public bool Named => named;

    public Func<TState, bool>? Until => until;

    public int MaxIterations => maxIterations;

    public TimeSpan? Every => every;

    public string Id { get; private set; } = "";

    public string EndPoint => $"{Id}#until";

    public string ExitLabel => until is null ? $"pass {maxIterations}" : $"{untilLabel}, or pass {maxIterations}";

    public GraphRoute<TState> Again { get; private set; } = GraphRoute<TState>.End;

    public GraphGroup Group { get; } = new(AgentGroupKind.Loop);

    public void Close(string id, GraphRoute<TState> again)
    {
        Id = id;
        Again = again;
        Group.Close(id, id[(id.LastIndexOf(PositionIds.Separator) + 1)..]);
    }

    public static IEnumerable<string> Problems(
        GraphCompilation<TState> graph, IEnumerable<GraphPosition<TState>> positions, Func<string, bool> underReportedPrefix)
    {
        const string rename = ".Repeat(..., name: \"...\")";
        var ids = positions.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var named in graph.Loops.GroupBy(loop => loop.Id, StringComparer.Ordinal).Where(named => !underReportedPrefix(named.Key)))
        {
            var loop = named.First();
            if (graph.IsMisnamed(named.Key))
            {
                yield return $"Loop name '{named.Key}' of {loop.Construct} is not valid. {PositionIds.Rule} Give the loop a valid name: {rename}.";
            }
            else if (named.Key.Length > PositionIds.MaxLength)
            {
                yield return $"Loop name '{named.Key}' of {loop.Construct} is {named.Key.Length} characters. A loop name with the prefixes of its " +
                    $"fragments is at most {PositionIds.MaxLength} characters. " +
                    $"{(loop.Named ? "Give the loop a shorter name" : "Give the loop a short name")}: {rename}, or shorten the name of a fragment around it.";
            }
            if (ids.Contains(named.Key))
            {
                yield return $"Loop '{named.Key}' of {loop.Construct} has the id of a position. Give the loop another name: {rename}.";
            }
            if (graph.Scopes.FirstOrDefault(scope => scope.Id == named.Key) is { } scope)
            {
                yield return $"Loop '{named.Key}' of {loop.Construct} has the prefix of {scope.Construct}, and the agent's chart draws each as a group " +
                    $"with that id. Give the loop another name: {rename}.";
            }
            if (named.Count() > 1)
            {
                var loops = $"{named.Count()} loops are named '{named.Key}': {string.Join(", ", named.Select(l => l.Construct))}.";
                yield return named.All(l => l.Named)
                    ? $"{loops} Give one another name: {rename}."
                    : $"{loops} A loop without a name takes the last part of its first position's id, so two loops can share one, as a loop whose " +
                        $"body starts with another loop does. Give one a name: {rename}.";
            }
        }
    }
}
