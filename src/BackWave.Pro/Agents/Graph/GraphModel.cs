using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackWave.Pro.Agents;

/// <summary>
/// One position of a graph: its id, the step type or the included agent class it runs (null for a routing
/// position, which runs only its route), the construct that made it (for messages), the route after it, and the
/// node delegate the definition holds for it. <see cref="Kind"/> and <see cref="TypeName"/> are what its topology shows.
/// </summary>
internal sealed record GraphPosition<TState>(
    string Id, Type? Step, string Construct, GraphRoute<TState> Exit, AgentNode<TState> Run)
{
    public required AgentPositionKind Kind { get; init; }

    public required string? TypeName { get; init; }

    public IReadOnlyList<GraphExit<TState>> Exits { get; init; } = [new(null, Exit)];

    /// <summary>The call that gives the position another id, such as <c>.Then&lt;PlanNode&gt;(name: "...")</c>, or null when no call names it.</summary>
    public string? Rename { get; init; }

    public Type? ChildAgent { get; init; }

    public IEnumerable<GraphEdge> Edges => Exits.SelectMany(exit => exit.Route.Edges(Id, exit.Label));
}

internal sealed record GraphExit<TState>(string? Label, GraphRoute<TState> Route);

/// <summary>
/// A prefix scope: a <c>Use</c> of a fragment or an <c>Include</c> of an agent class. <see cref="Id"/> is its
/// prefix with the prefixes of the scopes around it, and every position whose id starts with <see cref="Id"/>
/// and a <c>/</c> sits in it.
/// </summary>
internal sealed record GraphScope(string Id, string Construct);

/// <summary>A group of a graph's topology, which holds the positions and points its construct compiles.</summary>
internal sealed class GraphGroup(AgentGroupKind kind)
{
    public GraphGroup(AgentGroupKind kind, string id, string name)
        : this(kind) => Close(id, name);

    public AgentGroupKind Kind => kind;

    public string Id { get; private set; } = "";

    public string Name { get; private set; } = "";

    public void Close(string id, string name)
    {
        Id = id;
        Name = name;
    }
}

/// <summary>A choice or a fork, which is no position. <see cref="GraphCompilation{TState}.NumberPoints"/> sets its id once the whole graph has compiled.</summary>
internal sealed class GraphPoint(AgentPointKind kind, string prefix, IReadOnlyList<int> key, GraphGroup? group)
{
    public AgentPointKind Kind => kind;

    public string Prefix => prefix;

    public IReadOnlyList<int> Key => key;

    public GraphGroup? Group => group;

    public string Id { get; private set; } = "";

    public void Number(int number) => Id = prefix + (kind == AgentPointKind.Choice ? "branch#" : "parallel#") + number;
}

/// <summary>
/// A compiled graph: the position a run starts at, every position, every prefix scope, the DI registrations of
/// its steps and included classes, its moves with those of its included classes, its capabilities with those of
/// its included classes, and every problem found. <see cref="AgentGraph{TState}.Build"/> lowers it to a
/// definition when it has no problem.
/// </summary>
internal sealed record GraphModel<TState>(
    string Start, IReadOnlyList<GraphPosition<TState>> Positions, IReadOnlyList<GraphScope> Scopes,
    IReadOnlyList<Action<IServiceCollection>> Registrations, IReadOnlyDictionary<string, string> Moved, IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Problems)
{
    /// <summary>Every labeled edge, read from the positions' routes, each once.</summary>
    public IEnumerable<GraphEdge> Edges => Positions.SelectMany(p => p.Edges).Distinct();

    public IReadOnlyList<GraphPoint> NumberedPoints { get; init; } = [];

    public IReadOnlyList<GraphLoop<TState>> Loops { get; init; } = [];

    public IReadOnlyList<(GraphGroup Group, GraphGroup? Parent)> Groups { get; init; } = [];

    /// <summary>The innermost group of each position in a group, by position id.</summary>
    public IReadOnlyDictionary<string, GraphGroup> GroupOf { get; init; } = new Dictionary<string, GraphGroup>();
}

/// <summary>A part of a chain: one <c>Then</c>, one <c>Branch</c>, and so on.</summary>
internal abstract class GraphConstruct<TState>
{
    /// <summary>The method that adds the construct, such as <c>Then</c> or <c>Branch</c>, for messages.</summary>
    public abstract string Name { get; }

    /// <summary>
    /// Adds the construct's positions to <paramref name="graph"/> and returns the route that enters it.
    /// <paramref name="next"/> is the route that follows it, so a chain compiles from its end to its start.
    /// </summary>
    public abstract GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph);

    /// <summary>Adds each problem of the construct, and of the chains inside it, in the order they are written.</summary>
    public virtual void Check(List<string> problems)
    {
    }
}

internal sealed class GraphCompilation<TState>
{
    private readonly HashSet<string> _misnamed = new(StringComparer.Ordinal);
    private readonly List<int> _path = [];
    private readonly List<int> _chains = [0];
    private string? _scope;
    private GraphGroup? _group;

    public List<GraphPosition<TState>> Positions { get; } = [];

    public List<GraphScope> Scopes { get; } = [];

    public List<GraphPoint> Points { get; } = [];

    public List<(GraphGroup Group, GraphGroup? Parent)> Groups { get; } = [];

    /// <summary>The innermost group of each position in a group, by position id.</summary>
    public Dictionary<string, GraphGroup> GroupOf { get; } = new(StringComparer.Ordinal);

    public List<Action<IServiceCollection>> Registrations { get; } = [];

    public List<GraphLoop<TState>> Loops { get; } = [];

    /// <summary>The moves of the graph, each from an id a run may hold to the position that replaces it.</summary>
    public Dictionary<string, string> Moved { get; } = new(StringComparer.Ordinal);

    /// <summary>The capabilities the included agent classes declare.</summary>
    public List<string> Capabilities { get; } = [];

    public List<string> CompileProblems { get; } = [];

    /// <summary>
    /// The id of the position a construct names <paramref name="id"/>: the prefixes of the scopes the construct
    /// compiles in, each followed by a <c>/</c>, then <paramref name="id"/>. It records the id when
    /// <paramref name="id"/> breaks the id rule, for <see cref="IsMisnamed"/>.
    /// </summary>
    public string Qualify(string id)
    {
        var qualified = InScope(id);
        if (!PositionIds.IsValid(id))
        {
            _misnamed.Add(qualified);
        }
        return qualified;
    }

    /// <summary>True when the name a construct gave <paramref name="id"/>, before its prefixes, breaks the id rule.</summary>
    public bool IsMisnamed(string id) => _misnamed.Contains(id);

    /// <summary>
    /// Compiles <paramref name="compile"/> in a new scope named <paramref name="name"/> inside the current one, so
    /// every id it qualifies gets the prefix, and records the scope for <paramref name="construct"/>. The scope is a
    /// group of the topology too, of <paramref name="kind"/>, for the fragment or the agent class <paramref name="of"/>.
    /// </summary>
    public GraphRoute<TState> Scoped(string name, string construct, AgentGroupKind kind, string of, Func<GraphRoute<TState>> compile)
    {
        var outer = _scope;
        _scope = InScope(name);
        Scopes.Add(new GraphScope(_scope, construct));
        var entry = Grouped(new GraphGroup(kind, _scope, of), compile);
        _scope = outer;
        return entry;
    }

    /// <summary>
    /// Compiles <paramref name="compile"/> in <paramref name="group"/>, inside the current group: each position and
    /// point it adds that no inner group holds is in <paramref name="group"/>.
    /// </summary>
    public GraphRoute<TState> Grouped(GraphGroup group, Func<GraphRoute<TState>> compile)
    {
        Groups.Add((group, _group));
        var outer = _group;
        _group = group;
        var first = Positions.Count;
        var entry = compile();
        foreach (var position in Positions.Skip(first))
        {
            GroupOf.TryAdd(position.Id, group);
        }
        _group = outer;
        return entry;
    }

    /// <summary>
    /// <paramref name="name"/> with the prefixes of the scopes the construct compiles in, each followed by a
    /// <c>/</c>.
    /// </summary>
    public string InScope(string name) => _scope is null ? name : $"{_scope}{PositionIds.Separator}{name}";

    /// <summary>A new choice or fork of the construct that compiles now, in the current scope and group.</summary>
    public GraphPoint NewPoint(AgentPointKind kind)
    {
        var point = new GraphPoint(kind, _scope is null ? "" : $"{_scope}{PositionIds.Separator}", [.. _path], _group);
        Points.Add(point);
        return point;
    }

    /// <summary>Numbers the points of each kind in each scope from 1, in the order the chain is written.</summary>
    public void NumberPoints()
    {
        foreach (var same in Points.GroupBy(p => (p.Prefix, p.Kind)))
        {
            var number = 0;
            foreach (var point in same.OrderBy(p => p.Key, ChainOrder.Instance))
            {
                point.Number(++number);
            }
        }
    }

    /// <summary>
    /// Compiles <paramref name="constructs"/> in order, followed by <paramref name="next"/>, and returns the route
    /// that enters them.
    /// </summary>
    public GraphRoute<TState> Sequence(IReadOnlyList<GraphConstruct<TState>> constructs, GraphRoute<TState> next)
    {
        var chain = _chains[^1]++;
        for (var i = constructs.Count - 1; i >= 0; i--)
        {
            _path.AddRange([chain, i]);
            _chains.Add(0);
            next = constructs[i].Compile(next, this);
            _chains.RemoveAt(_chains.Count - 1);
            _path.RemoveRange(_path.Count - 2, 2);
        }
        return next;
    }

    /// <summary>Orders places in a chain as written: a construct before the constructs inside it, and those before the next construct.</summary>
    private sealed class ChainOrder : IComparer<IReadOnlyList<int>>
    {
        public static readonly ChainOrder Instance = new();

        public int Compare(IReadOnlyList<int>? x, IReadOnlyList<int>? y)
        {
            for (var i = 0; i < Math.Min(x!.Count, y!.Count); i++)
            {
                if (x[i] != y[i])
                {
                    return x[i].CompareTo(y[i]);
                }
            }
            return x.Count.CompareTo(y.Count);
        }
    }
}

/// <summary>A construct that is one position, such as a step, so a construct around it can add it and read its id.</summary>
internal abstract class PositionConstruct<TState>(PositionCall call) : GraphConstruct<TState>
{
    public PositionCall Call => call;

    public sealed override string Name => call.Method;

    public sealed override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
        => new GraphRoute<TState>.To(Position(next, graph));

    /// <summary>Adds the position, followed by <paramref name="next"/>, to <paramref name="graph"/>, and returns its id.</summary>
    public abstract string Position(GraphRoute<TState> next, GraphCompilation<TState> graph);
}

/// <summary>
/// <c>Then&lt;TStep&gt;()</c>, or a parallel block's <c>Branch&lt;TStep&gt;()</c>: a position that runs
/// <typeparamref name="TStep"/>, then routes over the state it returns.
/// </summary>
internal sealed class StepConstruct<TState, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStep>(PositionCall call)
    : PositionConstruct<TState>(call)
    where TStep : class, IAgentStep<TState>
{
    public override string Position(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var id = graph.Qualify(Call.Id);
        graph.Registrations.Add(static services => services.TryAddScoped<TStep>());
        graph.Positions.Add(new GraphPosition<TState>(id, typeof(TStep), Call.ToString(), next, Run)
        {
            Rename = Call.Rename,
            Kind = AgentPositionKind.Step,
            TypeName = PositionIds.TypeName(typeof(TStep)),
        });
        return id;

        async ValueTask<NodeResult<TState>> Run(IServiceProvider services, TState state, AgentContext context)
        {
            if (next is GraphRoute<TState>.BranchEnd && context.Branch is null)
            {
                return new NodeResult<TState>.Fail(
                    $"Position '{id}' is a branch of a Parallel block, and the run reached it outside the block's fan-out, " +
                    "because a deploy moved the position into the block while the run waited at it. " +
                    "To move a position into a Parallel block, give the branch a new id, and keep the old position until no run waits at it.");
            }
            var step = services.GetService(typeof(TStep)) as TStep ?? throw new InvalidOperationException(
                $"Step {typeof(TStep).Name} of position '{id}' is not registered. Add its agent with UseAgents(a => a.Add<TAgent>(...)).");
            var returned = await step.RunAsync(state, context).ConfigureAwait(false);
            return returned is null
                ? new NodeResult<TState>.Fail($"Step {typeof(TStep).Name} of position '{id}' returned null. A step returns the new state.")
                : GraphRoutes.After(id, next, returned, context);
        }
    }
}

/// <summary><c>Branch(...)</c>: a choice point in the route of the position before it.</summary>
internal sealed class BranchConstruct<TState>(IReadOnlyList<AgentBranchArm<TState>> arms) : GraphConstruct<TState>
{
    public override string Name => "Branch";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var point = graph.NewPoint(AgentPointKind.Choice);
        var conditional = arms.Where(arm => arm.Condition is not null)
            .Select(arm => new GraphRoute<TState>.Arm(arm.Condition!, arm.Label, arm.End.Compile(next, graph)))
            .ToList();
        var otherwise = arms.FirstOrDefault(arm => arm.Condition is null) is { } other ? other.End.Compile(next, graph) : next;
        return new GraphRoute<TState>.Choice(point, conditional, otherwise);
    }

    public override void Check(List<string> problems)
    {
        if (arms.Count == 0)
        {
            problems.Add("A Branch has no arms. Add one with When(...) or Otherwise().");
        }
        var otherwiseAt = -1;
        for (var i = 0; i < arms.Count; i++)
        {
            var arm = arms[i];
            arm.End.Check($"The arm {arm.Describe()} of a Branch", "an arm", problems);
            if (arm.Condition is null)
            {
                if (otherwiseAt >= 0)
                {
                    problems.Add("A Branch has two Otherwise() arms. Keep one.");
                }
                otherwiseAt = i;
            }
            else if (otherwiseAt >= 0)
            {
                problems.Add($"A Branch has the arm {arm.Describe()} after Otherwise(). Move it before Otherwise(), which takes every state the arms before it do not.");
            }
            foreach (var construct in arm.Constructs)
            {
                construct.Check(problems);
            }
        }
    }
}
