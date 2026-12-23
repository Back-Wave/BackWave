using System.Diagnostics.CodeAnalysis;

namespace BackWave.Pro.Agents;

public abstract partial class AgentChain<TState, TChain>
{
    /// <summary>
    /// Adds the steps and decisions of <paramref name="fragment"/>, in its order, then goes on with the rest of the
    /// chain. Each position of the fragment gets the prefix <c>name/</c>, with <paramref name="name"/> or else the
    /// fragment's own name, so <c>Then&lt;SearchNode&gt;()</c> inside a fragment named <c>deep-search</c> runs at
    /// <c>deep-search/search</c>. A fragment used twice needs another name at one of its uses.
    /// </summary>
    /// <remarks>
    /// The fragment's positions run in this graph's run, over its state, with its capabilities, limits, and
    /// policies, and cost no slot beyond their own steps. A <c>Complete()</c> or <c>Fail(...)</c> arm inside the
    /// fragment ends the whole run. Prefixes add up when a fragment uses another one
    /// (<c>outer/deep-search/search</c>), and a position id with its prefixes is at most 64 characters.
    /// <see cref="AgentGraph{TState}.Build"/> refuses a longer id, a name that breaks the id rule, a fragment with no
    /// steps, and two uses or includes under one prefix. A parked run stores the prefixed id, so renaming a fragment
    /// or the name it is used under renames its positions. A <c>Parallel</c> block inside a fragment names each branch
    /// by its prefixed position id, so the join of a block in <c>Use(fragment, name: "first")</c> reads
    /// <c>branches["first/search-web"]</c>, not <c>branches["search-web"]</c>.
    /// </remarks>
    /// <param name="fragment">The fragment to add.</param>
    /// <param name="name">
    /// The prefix of the fragment's positions here, or null for the fragment's own name. It follows the id rule:
    /// 1 to 64 ASCII letters, digits, <c>-</c>, and <c>_</c>, starting with a letter.
    /// </param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="fragment"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;ResearchState&gt;.Create("research")
    ///     .Then&lt;PlanNode&gt;()
    ///     .Use(ResearchFragments.DeepSearch)                       // deep-search/search, deep-search/evaluate
    ///     .Then&lt;CritiqueNode&gt;()
    ///     .Use(ResearchFragments.DeepSearch, name: "second-pass") // second-pass/search, second-pass/evaluate
    ///     .Then&lt;GenerateReportNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Use(AgentFragment<TState> fragment, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var construct = name is null ? $"Use(fragment '{fragment.Name}')" : $"Use(fragment '{fragment.Name}', name: \"{name}\")";
        Add(new UseConstruct<TState>(fragment, name ?? fragment.Name, construct));
        return (TChain)this;
    }

    /// <summary>
    /// Adds every node of the agent class <typeparamref name="TAgent"/>, with its own dynamic routing, under the
    /// prefix <c>prefix/</c>, then goes on with the rest of the chain when the class completes. The class keeps its
    /// node names, so its node <c>Classify</c> runs at <c>triage/Classify</c> under the prefix <c>triage</c>. The run
    /// enters at the class's start node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each node runs the class's own method, resolved from DI once per attempt, and the graph re-targets what it
    /// returns into the prefix: <c>Next.&lt;Node&gt;</c>, a delay, a proposed effect, a child start, and a fan-out go
    /// to the class's prefixed nodes. A suspend waits as it does in the class, and a <c>Fail</c> fails the run, as
    /// does a route to a node the class does not have, so it never reaches a graph position of that name. A
    /// <c>Complete</c> takes the graph's route after the include, so the step or decision after it runs over the
    /// state the class completed with. A node that runs as a branch of the class's own fan-out still completes only
    /// its branch. <see cref="AgentContext.Node"/> reads the prefixed name, as the run's history does. The include
    /// costs no slot beyond the class's own nodes.
    /// </para>
    /// <para>
    /// The graph declares the capabilities the class declares, so an effect an included node proposes is governed
    /// as it is in the class. Policies run as for any node of the graph: a policy scoped to the graph applies,
    /// and one that the class's own <c>Add</c> scopes to the class does not. A run of the graph runs under the
    /// graph's name, so a control scoped to the class's agent name acts on runs of the class, not on its nodes in
    /// the graph; scope it to the graph's name or to a capability. The graph's serializer context must
    /// list every signal, effect, and effect result the class uses. The class's moves move with the prefix, so a
    /// run at <c>triage/Old</c> goes on at <c>triage/New</c>.
    /// </para>
    /// <para>
    /// A parked run stores a prefixed id. A deploy that adds, renames, or removes a node of the class changes the
    /// graph's positions, so raise the graph's version in it. The same class can be included twice under two
    /// prefixes. Each node name of the class follows the id rule, and a position id with its prefixes is at most
    /// 64 characters. To reuse a graph's steps, use a fragment; <see cref="AgentGraph{TState}.Build"/> refuses an
    /// included graph agent, a graph that includes itself, and a class over another state type.
    /// </para>
    /// </remarks>
    /// <typeparam name="TAgent">
    /// An <see cref="AgentAttribute"/> class over the graph's state type. <c>UseAgents</c> registers it as scoped
    /// with the graph, unless the app registered it first; it need not be added as an agent of its own.
    /// </typeparam>
    /// <param name="prefix">
    /// The prefix of the class's nodes in this graph. It follows the id rule: 1 to 64 ASCII letters, digits,
    /// <c>-</c>, and <c>_</c>, starting with a letter.
    /// </param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="prefix"/> is null.</exception>
    /// <example>
    /// <code>
    /// [Agent("triage-router")]
    /// public sealed partial class TriageRouter(IClassifier classifier)
    /// {
    ///     [AgentNode(Start = true)]
    ///     public async Task&lt;NodeResult&lt;SupportState&gt;&gt; Classify(SupportState s, AgentContext context)
    ///         =&gt; await classifier.SeverityAsync(s.Ticket, context.CancellationToken) switch
    ///         {
    ///             Severity.Outage =&gt; Next.PageOnCall(s),
    ///             _ =&gt; Complete(s),
    ///         };
    ///
    ///     [AgentNode]
    ///     public NodeResult&lt;SupportState&gt; PageOnCall(SupportState s) =&gt; Complete(s with { Paged = true });
    /// }
    ///
    /// AgentGraph&lt;SupportState&gt;.Create("support-intake")
    ///     .Then&lt;AnalyzeTicketNode&gt;()
    ///     .Include&lt;TriageRouter&gt;("triage") // triage/Classify, triage/PageOnCall
    ///     .Then&lt;FinalizeNode&gt;()           // runs when TriageRouter completes
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Include<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAgent>(string prefix)
        where TAgent : class, IAgent<TState>
    {
        ArgumentNullException.ThrowIfNull(prefix);
        Add(new IncludeConstruct<TState, TAgent>(prefix));
        return (TChain)this;
    }
}
