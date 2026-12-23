namespace BackWave.Pro.Agents;

/// <summary>
/// A reusable part of an agent graph: a chain of steps and decisions with a name, which any graph of the same
/// state type adds with <see cref="AgentChain{TState, TChain}.Use"/>. The graph inlines the fragment's positions
/// in its own run, each under the prefix <c>name/</c>, so one fragment can run twice in one graph under two names.
/// </summary>
/// <remarks>
/// <para>
/// A fragment adds no slot and no run of its own. Its positions are positions of the graph that uses it: they
/// run in the graph's run, over the graph's state, with the graph's capabilities, limits, and policies, and they
/// show in the run's history by their prefixed ids, such as <c>deep-search/search</c>. A fragment can use
/// another fragment, and the prefixes add up: <c>outer/deep-search/search</c>. To run steps over another state
/// type, or with their own history, limits, and budget, start an agent as a child run instead.
/// </para>
/// <para>
/// A prefixed id is a wire identity like any position id: a parked run stores it. Renaming a fragment, or the
/// name a graph uses it under, renames every position inside it.
/// </para>
/// </remarks>
/// <typeparam name="TState">The state type of the graphs that use the fragment.</typeparam>
/// <example>
/// <code>
/// public static class ResearchFragments
/// {
///     // deep-search/search, deep-search/search-again, deep-search/evaluate
///     public static readonly AgentFragment&lt;ResearchState&gt; DeepSearch =
///         AgentFragment&lt;ResearchState&gt;.Create("deep-search", f =&gt; f
///             .Then&lt;SearchNode&gt;()
///             .Branch(branch =&gt; branch
///                 .When(s =&gt; s.Findings.Count &lt; 3)
///                     .Then&lt;SearchNode&gt;(name: "search-again"))
///             .Then&lt;EvaluateNode&gt;());
/// }
///
/// public static AgentDefinition Definition { get; } = AgentGraph&lt;ResearchState&gt;
///     .Create("research")
///     .Then&lt;PlanNode&gt;()
///     .Use(ResearchFragments.DeepSearch)                       // deep-search/...
///     .Then&lt;CritiqueNode&gt;()
///     .Use(ResearchFragments.DeepSearch, name: "second-pass") // second-pass/...
///     .Then&lt;GenerateReportNode&gt;()
///     .Build();
/// </code>
/// </example>
public sealed class AgentFragment<TState>
{
    private AgentFragment(string name, IReadOnlyList<GraphConstruct<TState>> constructs)
    {
        Name = name;
        Constructs = constructs;
    }

    /// <summary>
    /// The fragment's name: the prefix of its positions, unless the graph uses it under another name.
    /// </summary>
    public string Name { get; }

    internal IReadOnlyList<GraphConstruct<TState>> Constructs { get; }

    /// <summary>Creates a fragment named <paramref name="name"/> from the chain that <paramref name="build"/> writes.</summary>
    /// <param name="name">
    /// The prefix of the fragment's positions: 1 to 64 ASCII letters, digits, <c>-</c>, and <c>_</c>, starting
    /// with a letter. The graph's <c>Build()</c> checks it, with every position id inside the fragment.
    /// </param>
    /// <param name="build">Adds the fragment's steps and decisions, in the order a run takes them.</param>
    /// <returns>
    /// The fragment, to use in any graph of <typeparamref name="TState"/>. It keeps the chain as
    /// <paramref name="build"/> left it, so it is safe to share in a static field.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="build"/> is null.</exception>
    /// <example>
    /// <code>
    /// public static readonly AgentFragment&lt;SupportState&gt; Triage =
    ///     AgentFragment&lt;SupportState&gt;.Create("triage", f =&gt; f
    ///         .Then&lt;ClassifyNode&gt;()
    ///         .Branch(branch =&gt; branch
    ///             .When(s =&gt; s.Severity == Severity.Outage)
    ///                 .Then&lt;PageOnCallNode&gt;()));
    /// </code>
    /// </example>
    public static AgentFragment<TState> Create(string name, Action<AgentFragmentChain<TState>> build)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(build);
        var chain = new AgentFragmentChain<TState>();
        build(chain);
        return new AgentFragment<TState>(name, [.. chain.Constructs]);
    }
}

/// <summary>
/// The chain of an <see cref="AgentFragment{TState}"/>, which <see cref="AgentFragment{TState}.Create"/> passes
/// to its build action. It takes every step and decision an <see cref="AgentGraph{TState}"/> takes.
/// </summary>
/// <typeparam name="TState">The state type of the graphs that use the fragment.</typeparam>
public sealed class AgentFragmentChain<TState> : AgentChain<TState, AgentFragmentChain<TState>>
{
    internal AgentFragmentChain()
    {
    }
}
