using System.Diagnostics.CodeAnalysis;

namespace BackWave.Pro.Agents;

/// <summary>
/// A chain of an agent graph: positions and decisions that run in the order you write them. An
/// <see cref="AgentGraph{TState}"/> is a chain, and so is each arm of a <see cref="Branch"/>. Each method adds
/// to the end of the chain and returns the chain, so the calls read top to bottom in the order a run takes them.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
/// <typeparam name="TChain">The chain type itself, which each method returns.</typeparam>
public abstract partial class AgentChain<TState, TChain>
    where TChain : AgentChain<TState, TChain>
{
    private readonly List<GraphConstruct<TState>> _constructs = [];

    private protected AgentChain()
    {
    }

    internal IReadOnlyList<GraphConstruct<TState>> Constructs => _constructs;

    /// <summary>
    /// Adds a position that runs <typeparamref name="TStep"/> and then goes on with the rest of the chain. The
    /// position's id is <paramref name="name"/>, or else the step type's name in kebab case without one
    /// <c>Node</c> or <c>Step</c> suffix: <c>GenerateReportNode</c> runs at <c>generate-report</c> and
    /// <c>ThinkStep</c> at <c>think</c>. A run stores the id of the position it waits at, so treat an id like an
    /// agent name: renaming the step type renames its default id. To keep the id, pass the old id as <paramref name="name"/>.
    /// </summary>
    /// <remarks>
    /// Only the last suffix drops (<c>ThinkStepNode</c> is <c>think-step</c>), and a type named only
    /// <c>Node</c> or <c>Step</c> keeps its name (<c>node</c>, <c>step</c>).
    /// An id is 1 to 64 characters of ASCII letters, digits, <c>-</c>, and <c>_</c>, and starts with a letter.
    /// Inside a fragment, the graph puts the fragment's prefix and a <c>/</c> before it, and the whole id is at most
    /// 64 characters. Every position of a graph has its own id, so a step that runs twice in one graph needs a name at one of
    /// them, and so do two step types whose default ids match, such as <c>ThinkStep</c> and <c>ThinkNode</c>.
    /// <see cref="AgentGraph{TState}.Build"/> refuses a duplicate id or an id that breaks the rule.
    /// </remarks>
    /// <typeparam name="TStep">
    /// The step to run. It resolves from DI once per attempt. <c>UseAgents</c> registers a concrete class
    /// itself; register an interface or an abstract step type with its implementation before <c>UseAgents</c>.
    /// </typeparam>
    /// <param name="name">The position's id, or null for the id the step type gives.</param>
    /// <returns>This chain.</returns>
    /// <example>
    /// <code>
    /// AgentGraph&lt;ResearchState&gt;.Create("research")
    ///     .Then&lt;SearchNode&gt;()                     // position "search"
    ///     .Then&lt;SearchNode&gt;(name: "search-again") // the same step at a second position
    ///     .Then&lt;GenerateReportNode&gt;()             // position "generate-report"
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Then<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStep>(string? name = null)
        where TStep : class, IAgentStep<TState>
    {
        Add(new StepConstruct<TState, TStep>(new PositionCall("Then", typeof(TStep), name)));
        return (TChain)this;
    }

    /// <summary>
    /// Adds a decision. The route of the position before it takes the first arm whose condition holds over the
    /// state that position committed, or the <c>Otherwise()</c> arm when none holds, and with no
    /// <c>Otherwise()</c> it goes on past the branch. An arm runs its own chain, then the rest of this chain,
    /// unless it ends the run with <c>Complete()</c> or <c>Fail(...)</c>. After a step, the decision costs no slot of its own.
    /// </summary>
    /// <remarks>
    /// A condition must be a pure function of the state: it reads only the state it is given, and the same
    /// state always gives the same answer. It runs over a fresh copy deserialized from the bytes the run
    /// commits, so it sees exactly what the stored state holds, and a member the serializer skips reads as its
    /// default. A condition that throws fails the run at once, because a retry over the same state would throw
    /// again. Under <c>BackWaveHarness</c>, the route runs twice, over two fresh copies, and two different answers fail
    /// the run, so a test catches a condition whose two runs disagree. A graph that starts with a branch starts at a
    /// routing position named <c>start</c>, which runs no step.
    /// A step added before that branch removes the <c>start</c> position, so add one only when no live run can be at it.
    /// </remarks>
    /// <param name="branch">Adds the arms, in the order they are tried.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="branch"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;SupportState&gt;.Create("support-intake")
    ///     .Then&lt;AnalyzeTicketNode&gt;()
    ///     .Branch(branch =&gt; branch
    ///         .When(s =&gt; s.Severity == Severity.Outage)
    ///             .Then&lt;PageOnCallNode&gt;()
    ///         .When(s =&gt; s.Severity == Severity.Spam)
    ///             .Fail(s =&gt; $"ticket {s.TicketId} is spam")
    ///         .Otherwise()
    ///             .Then&lt;DraftResponseNode&gt;())
    ///     .Then&lt;FinalizeNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Branch(Action<AgentBranchBuilder<TState>> branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        var builder = new AgentBranchBuilder<TState>();
        branch(builder);
        Add(new BranchConstruct<TState>(builder.Arms));
        return (TChain)this;
    }

    private protected virtual void Add(GraphConstruct<TState> construct) => _constructs.Add(construct);
}
