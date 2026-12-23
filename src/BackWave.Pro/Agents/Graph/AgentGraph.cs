namespace BackWave.Pro.Agents;

/// <summary>
/// Writes an agent as a graph: a chain of steps and decisions over reusable <see cref="IAgentStep{TState}"/>
/// classes. <see cref="Build"/> returns the same kind of <see cref="AgentDefinition{TState}"/> that an
/// <see cref="AgentAttribute"/> class gets, so a graph agent registers, starts, takes controls,
/// and runs on <c>BackWaveHarness</c> like any other agent.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="AgentChain{TState, TChain}.Then{TStep}"/> adds a position: one node of the agent, which runs
/// its step in a slot of its own. After the step returns, the graph's route decides what runs next. The route
/// runs inside the same slot, over a fresh copy deserialized from the bytes the slot commits, and the slot
/// commits the state and the route together. A step never names what runs after it, so one step can serve many
/// graphs. A <see cref="AgentChain{TState, TChain}.Branch"/> after a step is part of that step's route and costs
/// no slot, so such a graph runs the same number of slots as the same agent written as a class, and so does a
/// <see cref="AgentChain{TState, TChain}.Delay"/>. A graph that starts with a Branch, a Parallel block, or a Delay
/// spends one slot at a routing position named <c>start</c>.
/// </para>
/// <para>
/// <see cref="AgentChain{TState, TChain}.WaitFor{TSignal}"/>, <see cref="AgentChain{TState, TChain}.Propose{TEffect, TResult}"/>,
/// and <see cref="AgentChain{TState, TChain}.Child{TAgent, TChildState}"/> each add a position that waits durably: for a
/// signal, for a governed effect's decision, or for a child run. The run enters the position again with what it
/// waited for, and the position folds that into the state with a pure function before the route decides.
/// </para>
/// <para>
/// Under <c>BackWaveHarness</c>, each route, fold, effect factory, and child start runs twice, each time over its own
/// fresh copy of the state, and a run whose two answers differ fails at once with both answers. So a test catches a
/// function that reads anything else that changes between its two runs, such as a static counter. A function that
/// reads a clock or a random number is caught only when its two runs happen to differ. A worker host runs each one
/// once.
/// </para>
/// <para>
/// A run stores the id of the position it waits at. A deploy can add positions and change any decision, and
/// parked runs take the new decisions. To rename or remove a position that a live run can be at, map its old id
/// with <see cref="Moved"/> and raise <see cref="Version"/>. <see cref="AgentDefinition.Topology"/> holds the
/// graph's positions and edges, and charts them for a test that checks the chart in.
/// </para>
/// </remarks>
/// <typeparam name="TState">The agent's state type, which every step takes and returns.</typeparam>
/// <example>
/// <code>
/// public sealed class SupportIntakeAgent : IAgent&lt;SupportState&gt;
/// {
///     public static AgentDefinition Definition { get; } = AgentGraph&lt;SupportState&gt;
///         .Create("support-intake")
///         .Requires("tickets.update")
///         .Then&lt;AnalyzeTicketNode&gt;()
///         .Branch(branch =&gt; branch
///             .When(s =&gt; s.Severity == Severity.Outage)
///                 .Then&lt;PageOnCallNode&gt;())
///         .Then&lt;FinalizeNode&gt;()
///         .Build();
/// }
///
/// // Registration, start, controls, and the run's status are those of any agent.
/// builder.Services.UseAgents(agents =&gt; agents.Add&lt;SupportIntakeAgent&gt;(o =&gt; o.Json(AppJsonContext.Default)));
/// var runId = await agentClient.StartAsync&lt;SupportIntakeAgent, SupportState&gt;(new SupportState(ticket));
/// </code>
/// </example>
public sealed class AgentGraph<TState> : AgentChain<TState, AgentGraph<TState>>
{
    private readonly string _name;
    private readonly List<string> _capabilities = [];
    private readonly GraphApprovals _approvals = new();
    private readonly List<(string From, string To)> _moves = [];
    private int _version = 1;

    private AgentGraph(string name) => _name = name;

    /// <summary>Starts the graph of the agent named <paramref name="name"/>.</summary>
    /// <param name="name">
    /// The agent's stable identity in storage, 1 to 128 visible ASCII characters with no space. Every run
    /// records it, so renaming the class that holds the graph never changes it.
    /// </param>
    /// <returns>An empty graph, to add steps to.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <example>
    /// <code>
    /// public static AgentDefinition Definition { get; } = AgentGraph&lt;ResearchState&gt;
    ///     .Create("research")
    ///     .Then&lt;PlanNode&gt;()
    ///     .Then&lt;SearchNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public static AgentGraph<TState> Create(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new AgentGraph<TState>(name);
    }

    /// <summary>
    /// Sets the definition version every new run records. Defaults to 1. A run does not pin to it: after a
    /// deploy, every run takes the graph the host has. Raise it in a deploy that adds, renames, or removes a
    /// position. Then a run that an older version routed to a position this graph lacks, and that no
    /// <see cref="Moved"/> maps, fails at once, with the fix in its reason. Without the raise, it fails only after
    /// the step's retries.
    /// </summary>
    /// <param name="version">The version, 1 or more.</param>
    /// <returns>This graph.</returns>
    public AgentGraph<TState> Version(int version)
    {
        _version = version;
        return this;
    }

    /// <summary>
    /// Declares capabilities the agent may use: its ceiling. A governed effect that requires a capability
    /// outside this set is denied. Every run records them at its start, so a control at one capability finds the
    /// runs that may use it. Each call adds to the set.
    /// </summary>
    /// <param name="capabilities">Each 1 to 128 visible ASCII characters with no space, such as <c>payments.refund</c>.</param>
    /// <returns>This graph.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="capabilities"/> is null.</exception>
    public AgentGraph<TState> Requires(params string[] capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        _capabilities.AddRange(capabilities);
        return this;
    }

    /// <summary>
    /// Asks a person to approve each <typeparamref name="TEffect"/> that a run of this agent proposes when
    /// <paramref name="predicate"/> holds, and allows the others. It adds one policy of the effect, scoped to this
    /// agent, that returns RequireApproval with <paramref name="reason"/> when the predicate is true and Allow
    /// otherwise. Its Allow covers the effect, so a proposal it allows dispatches with no other policy, as long as
    /// the graph declares every capability the effect requires, with <see cref="Requires"/> or through a class it
    /// includes. It decides each proposal of a run of this agent, also one inside a fragment or from an included
    /// class's node. For a run of any other agent the policy abstains: it does not run, does not deny, and does not
    /// cover the effect, so that run's own policies decide.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It decides together with every other policy of the effect for this agent: those of
    /// <see cref="AgentOptions.Policy{TEffect}"/> and of <see cref="GovernanceBuilder.Policy{TEffect}"/>. Any
    /// policy that denies wins over its ask and its Allow. The predicate runs in the governed step, over the effect
    /// parsed from the proposal, and again after an approval comes, before the dispatch; any approver's approval
    /// meets its ask. It must not do I/O. It is a policy, not a route: the decision record keeps each answer, so the
    /// BackWave analyzer does not check it as it checks a route, and it may read a value that the code around it
    /// captures, such as a limit from configuration. When it throws, the effect is denied with reason code
    /// <c>policy-threw</c>, for this agent only.
    /// </para>
    /// <para>
    /// Decision records and their trace name the policy <c>RequireApproval&lt;TEffect&gt; of graph &lt;name&gt; version
    /// &lt;version&gt;</c>, with the effect's type name and this graph's name and <see cref="Version"/>, for example
    /// <c>RequireApproval&lt;IssueRefund&gt; of graph customer-support version 2</c>. Two calls for one effect would
    /// record one name, so a graph asks once per effect: <see cref="Build"/> refuses a second call for the same effect.
    /// It also refuses a call whose reason is empty or white space.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEffect">
    /// The effect it decides, registered with <see cref="GovernanceBuilder.Effect{TEffect, TResult, THandler}"/>.
    /// <c>UseAgents</c> throws <see cref="InvalidOperationException"/> when no <see cref="AgentsBuilder.UseGovernance"/>
    /// call registers it, with the same reason as for a policy of every agent.
    /// </typeparam>
    /// <param name="predicate">True when the effect needs a person's approval.</param>
    /// <param name="reason">Why it needs one, as the decision record shows it.</param>
    /// <returns>This graph.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="predicate"/> or <paramref name="reason"/> is null.</exception>
    /// <example>
    /// <code>
    /// public sealed class CustomerSupportAgent : IAgent&lt;SupportState&gt;
    /// {
    ///     public static AgentDefinition Definition { get; } = AgentGraph&lt;SupportState&gt;
    ///         .Create("customer-support")
    ///         .Requires("customers.read", "tickets.update", "payments.refund")
    ///         .RequireApproval&lt;IssueRefund&gt;(refund =&gt; refund.Amount &gt; 50m, reason: "a refund over 50.00 needs a person")
    ///         .Then&lt;AnalyzeTicketNode&gt;()
    ///         .Propose&lt;IssueRefund, RefundReceipt&gt;(
    ///             s =&gt; new IssueRefund(s.OrderId, s.RefundAmount),
    ///             onOutcome: (s, outcome) =&gt; s.Apply(outcome))
    ///         .Then&lt;FinalizeNode&gt;()
    ///         .Build();
    /// }
    ///
    /// // The effect and its handler stay in the host.
    /// builder.Services.UseAgents(agents =&gt; agents
    ///     .Add&lt;CustomerSupportAgent&gt;(o =&gt; o.Json(AppJsonContext.Default))
    ///     .UseGovernance(g =&gt; g.Effect&lt;IssueRefund, RefundReceipt, RefundHandler&gt;()));
    /// </code>
    /// </example>
    public AgentGraph<TState> RequireApproval<TEffect>(Func<TEffect, bool> predicate, string reason)
        where TEffect : class, IEffectContract
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(reason);
        _approvals.Add(predicate, reason);
        return this;
    }

    /// <summary>
    /// Maps the id <paramref name="from"/>, which a deploy renamed or removed, to the position
    /// <paramref name="to"/>, so a run that waits at <paramref name="from"/> goes on at <paramref name="to"/>.
    /// Without the move, such a run fails, because the graph has no position <paramref name="from"/>. The run's
    /// history records the new id from then on.
    /// </summary>
    /// <remarks>
    /// Raise <see cref="Version"/> in the same deploy, because the rename removes a position. Keep the move until
    /// no live run can be at <paramref name="from"/>. <see cref="Build"/> refuses a move from a position the graph
    /// has, a move to a position it lacks, and two moves from one id. The ids are whole, with the prefix of each
    /// fragment and include around the position, such as <c>deep-search/search</c>.
    /// </remarks>
    /// <param name="from">The id a run may still wait at, which the graph no longer has.</param>
    /// <param name="to">The id of the position that replaces it.</param>
    /// <returns>This graph.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="from"/> or <paramref name="to"/> is null.</exception>
    /// <example>
    /// <code>
    /// // Version 1 waited at 'editor-review'. Version 2 names the wait 'review', and a run parked at the old id goes on there.
    /// AgentGraph&lt;DraftState&gt;.Create("press-release")
    ///     .Version(2)
    ///     .Then&lt;WriteDraftNode&gt;()
    ///     .WaitFor&lt;EditorReview&gt;(TimeSpan.FromDays(2), (s, review) =&gt; s.Apply(review), name: "review")
    ///     .Then&lt;PublishNode&gt;()
    ///     .Moved("editor-review", "review")
    ///     .Build();
    /// </code>
    /// </example>
    public AgentGraph<TState> Moved(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        _moves.Add((from, to));
        return this;
    }

    /// <summary>
    /// Checks the whole graph and returns its definition: one node per position, the position a run starts
    /// at, the agent's name, version, and capabilities with those of the classes it includes, its moves with those
    /// of those classes, its topology, and the steps and included classes that <c>UseAgents</c> registers. A graph
    /// that starts with a position starts at that position. A graph that starts with a branch, a parallel block, or a
    /// delay starts at a routing position named <c>start</c>, which runs no step and takes its route over the run's
    /// initial state.
    /// </summary>
    /// <returns>The definition, for the agent class's static <c>Definition</c>.</returns>
    /// <exception cref="InvalidAgentGraphException">
    /// The graph has problems, all listed: an invalid name, version, or capability; two
    /// <see cref="RequireApproval{TEffect}"/> calls for one effect, or one with an empty or white-space reason; no
    /// steps; a position id that breaks the id rule, is longer than 64 characters with its prefixes, or that two
    /// positions share; a fragment name or an include prefix that breaks the id rule, a fragment with no steps, two
    /// uses or includes under one prefix, an included graph agent, a graph that includes itself, an included class
    /// over another state type, or an included class's node name that breaks the id rule; a branch with no arms, an
    /// empty arm, an arm after <c>Otherwise()</c> or a second <c>Otherwise()</c>, or a step after an arm's end; a
    /// parallel block with no branches or more than 15, with no join or a second one, or with a branch after its
    /// join; a negative delay, or a delay that can be followed by something other than a position; a wait with a
    /// negative timeout, for a reserved signal name, or with a timeout path that has no timeout, is empty, or has a
    /// step after its end; a loop with no <c>MaxIterations</c>, a cap below 1, an <c>Every</c> of zero or less, an
    /// empty body, a body that does not start with a position, a step after its <c>Until</c>, <c>MaxIterations</c>,
    /// or <c>Every</c>, one of those set twice, or a name that breaks the id rule, is longer than 64 characters with
    /// its prefixes, that a position or another loop has, or that is the prefix of a <c>Use</c> or <c>Include</c>; a
    /// position that no route reaches; or a move from a position the graph has, to a position it lacks, or from an id
    /// that another move maps.
    /// </exception>
    /// <example>
    /// <code>
    /// public sealed class ResearchAgent : IAgent&lt;ResearchState&gt;
    /// {
    ///     public static AgentDefinition Definition { get; } = AgentGraph&lt;ResearchState&gt;
    ///         .Create("research")
    ///         .Then&lt;PlanNode&gt;()
    ///         .Then&lt;SearchNode&gt;()
    ///         .Build();
    /// }
    /// </code>
    /// </example>
    public AgentDefinition<TState> Build()
    {
        var graph = Compile();
        if (graph.Problems.Count > 0)
        {
            throw new InvalidAgentGraphException(_name, graph.Problems);
        }
        return new AgentDefinition<TState>(
            _name, _version, graph.Start, graph.Positions.ToDictionary(p => p.Id, p => p.Run, StringComparer.Ordinal), graph.Capabilities, graph.Moved)
        {
            Registrations = graph.Registrations,
            IsGraph = true,
            Policies = _approvals.Policies(_name, _version),
            Children = [.. graph.Positions.Where(p => p.ChildAgent is not null).Select(p => (p.Id, p.ChildAgent!))],
            Topology = GraphTopology.Of(_name, _version, graph),
        };
    }

    /// <summary>Compiles the graph into its positions and routes, and finds every problem.</summary>
    internal GraphModel<TState> Compile()
    {
        var problems = new List<string>();
        if (!ScopeAttributes.IsValue(_name))
        {
            problems.Add($"The agent name '{_name}' is not 1 to {ScopeAttributes.MaxValueLength} visible ASCII characters with no space.");
        }
        if (_version < 1)
        {
            problems.Add($"Version is {_version}. A version is 1 or more.");
        }
        problems.AddRange(_capabilities.Where(c => !ScopeAttributes.IsValue(c)).Select(c =>
            $"Capability '{c}' is not 1 to {ScopeAttributes.MaxValueLength} visible ASCII characters with no space."));
        problems.AddRange(_approvals.Problems(_name, _version));
        if (Constructs.Count == 0)
        {
            problems.Add("The graph has no steps. Add one with Then<TStep>().");
        }

        foreach (var construct in Constructs)
        {
            construct.Check(problems);
        }

        var compilation = new GraphCompilation<TState>();
        var entry = compilation.Sequence(Constructs, GraphRoute<TState>.End);
        compilation.NumberPoints();
        problems.AddRange(compilation.CompileProblems);
        string start;
        if (entry is GraphRoute<TState>.To first)
        {
            start = first.Position;
        }
        else
        {
            start = PositionIds.Start;
            var before = Constructs is [var leading, ..] ? $"before the first {leading.Name}" : "of a graph with no steps";
            compilation.Positions.Add(new GraphPosition<TState>(
                start, null, $"the routing position {before}", entry,
                (_, state, context) => ValueTask.FromResult(GraphRoutes.Route(PositionIds.Start, entry, new Committed<TState>(state, null), context)))
            {
                Kind = AgentPositionKind.Route,
                TypeName = null,
            });
        }

        var (positions, unreached) = InRunOrder(start, compilation.Positions);
        var clashes = Clashes(compilation.Scopes);
        problems.AddRange(clashes.Select(clash =>
            $"{clash.Count} blocks put their positions under the prefix '{clash[0].Id}': {string.Join(", ", clash.Select(s => s.Construct))}. " +
            "Give each its own name: .Use(fragment, name: \"...\") or .Include<TAgent>(\"...\")."));
        foreach (var shared in positions.GroupBy(p => p.Id, StringComparer.Ordinal))
        {
            var named = shared.LastOrDefault(p => p.Rename is not null)?.Rename;
            var rename = named ?? ".Then<TStep>(name: \"...\")";
            if (compilation.IsMisnamed(shared.Key))
            {
                problems.Add($"Position id '{shared.Key}' of {shared.First().Construct} is not valid. {PositionIds.Rule} Give it a name: {rename}.");
            }
            else if (shared.Key.Length > PositionIds.MaxLength)
            {
                problems.Add($"Position id '{shared.Key}' of {shared.First().Construct} is {shared.Key.Length} characters. An id with the prefixes of " +
                    $"its fragments and includes is at most {PositionIds.MaxLength} characters. " +
                    (named is null
                        ? "Shorten the prefix of the include or the name of a fragment around it, or rename the node in its agent class."
                        : $"Give it a shorter name with {named}, or shorten the name of a fragment or include around it."));
            }
            if (shared.Count() > 1 && !clashes.Any(clash => shared.Key.StartsWith(clash[0].Id + PositionIds.Separator, StringComparison.Ordinal)))
            {
                problems.Add($"{shared.Count()} positions have the id '{shared.Key}': {string.Join(", ", shared.Select(p => p.Construct))}. " +
                    $"Give one a name: {rename}.");
            }
        }
        problems.AddRange(GraphLoop<TState>.Problems(
            compilation, positions, id => clashes.Any(clash => id.StartsWith(clash[0].Id + PositionIds.Separator, StringComparison.Ordinal))));
        problems.AddRange(unreached.Select(lost =>
            $"No route reaches position '{lost.Id}' of {lost.Construct}, because every arm of a Branch before it ends the run. Remove it, or let an arm go on."));
        var moved = Moves(positions, compilation.Moved, problems);
        return new GraphModel<TState>(
            start, positions, compilation.Scopes, compilation.Registrations, moved, [.. _capabilities, .. compilation.Capabilities], problems)
        {
            NumberedPoints = compilation.Points,
            Loops = compilation.Loops,
            Groups = compilation.Groups,
            GroupOf = compilation.GroupOf,
        };
    }

    /// <summary>
    /// The graph's moves with those of its included classes, <paramref name="included"/>. Each problem of a move
    /// goes into <paramref name="problems"/>: a move from a position the graph has, a move to a position it lacks,
    /// or two moves from one id.
    /// </summary>
    private Dictionary<string, string> Moves(List<GraphPosition<TState>> positions, IReadOnlyDictionary<string, string> included, List<string> problems)
    {
        var ids = positions.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var moved = new Dictionary<string, string>(included, StringComparer.Ordinal);
        foreach (var (from, to) in _moves)
        {
            var call = $".Moved(\"{from}\", \"{to}\")";
            if (ids.Contains(from))
            {
                problems.Add($"{call} moves '{from}', which is a position of the graph. A move maps only an id the graph no longer has. " +
                    "Remove the move, or give the position another id.");
            }
            if (!ids.Contains(to))
            {
                problems.Add($"{call} moves to '{to}', which is not a position of the graph. " +
                    $"Move it to a position the graph has: {string.Join(", ", positions.Select(p => p.Id))}.");
            }
        }
        foreach (var same in _moves.GroupBy(m => m.From, StringComparer.Ordinal))
        {
            var calls = same.Select(m => $".Moved(\"{m.From}\", \"{m.To}\")").ToList();
            if (included.TryGetValue(same.Key, out var by))
            {
                calls.Add($"the [AgentNode(MovedFrom)] of an included class, to '{by}'");
            }
            if (calls.Count > 1)
            {
                problems.Add($"{calls.Count} moves map '{same.Key}': {string.Join(", ", calls)}. A run at '{same.Key}' goes on at one position. Keep one move.");
            }
            moved.TryAdd(same.Key, same.First().To);
        }
        return moved;
    }

    /// <summary>
    /// The scopes that share a prefix, each group with every scope that has it, leaving out a group inside another
    /// group.
    /// </summary>
    private static List<List<GraphScope>> Clashes(List<GraphScope> scopes)
    {
        var clashes = scopes.GroupBy(s => s.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.ToList()).ToList();
        return [.. clashes.Where(clash => !clashes.Any(outer => clash[0].Id.StartsWith(outer[0].Id + PositionIds.Separator, StringComparison.Ordinal)))];
    }

    /// <summary>
    /// The positions in the order a run first reaches them from <paramref name="start"/>, breadth first along
    /// the edges and the undeclared routes of included nodes, which reads like the chain, then those none reaches.
    /// </summary>
    private static (List<GraphPosition<TState>> Ordered, List<GraphPosition<TState>> Unreached) InRunOrder(
        string start, List<GraphPosition<TState>> positions)
    {
        var byId = positions.ToLookup(p => p.Id, StringComparer.Ordinal);
        var edges = positions
            .SelectMany(p => p.Exit.Undeclared.Select(to => (From: p.Id, To: to)).Concat(p.Edges.Select(e => (e.From, e.To))))
            .ToLookup(e => e.From, e => e.To, StringComparer.Ordinal);
        var ordered = new List<GraphPosition<TState>>(positions.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        var queue = new Queue<string>([start]);
        while (queue.TryDequeue(out var at))
        {
            ordered.AddRange(byId[at]);
            foreach (var to in edges[at].Where(seen.Add))
            {
                queue.Enqueue(to);
            }
        }
        var unreached = positions.Where(p => !seen.Contains(p.Id)).ToList();
        return ([.. ordered, .. unreached], unreached);
    }
}
