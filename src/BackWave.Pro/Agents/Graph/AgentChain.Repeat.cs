namespace BackWave.Pro.Agents;

public abstract partial class AgentChain<TState, TChain>
{
    /// <summary>
    /// Adds a loop: its body runs once per pass, and after each pass the loop ends when its
    /// <see cref="AgentLoop{TState}.Until"/> condition holds or the pass reaches its
    /// <see cref="AgentLoop{TState}.MaxIterations"/> cap. Otherwise the next pass starts at the body's first position,
    /// after the <see cref="AgentLoop{TState}.Every"/> wait when the loop has one. When the loop ends, the run goes on
    /// with the rest of this chain. The test after each pass is part of the route of the body's last position, so it
    /// costs no slot, and a graph that starts with a loop starts at the loop's first position.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run counts the passes itself, beside the state, under the loop's name, so a loop cap never needs a
    /// counter in the state. The count is committed with each route, so it survives a wait for a signal, a governed
    /// effect, a child run, a parallel block, a delay, a new segment, and an operator's rerun. Nested loops count
    /// apart, and each pass of the outer loop runs the inner loop from its first pass.
    /// </para>
    /// <para>
    /// The loop's name is <paramref name="name"/>, or else the id of its first position, without the prefix of a
    /// fragment or include, followed by <c>-loop</c>: a loop that starts at <c>search</c> is <c>search-loop</c>. Inside
    /// a fragment, the name gets the fragment's prefix, as a position id does. A run inside the loop stores its count
    /// under the name, so treat the name like a position id: renaming the loop, or its first position when the loop
    /// takes its default name, starts the count of a run inside it again from pass 1. A run whose count is at or above a
    /// cap that a deploy lowered ends the loop after its pass.
    /// </para>
    /// <para>
    /// The body starts with a position, such as a <c>Then</c>, a <c>WaitFor</c>, a <c>Propose</c>, a <c>Child</c>, or
    /// an <c>Include</c>, because each pass goes back to it. <see cref="AgentGraph{TState}.Build"/> refuses a loop
    /// with no <c>MaxIterations</c>, a cap below 1, an <c>Every</c> of zero or less, an empty body, a body that
    /// starts with a branch, a parallel block, or a delay, a step after <c>Until</c>, <c>MaxIterations</c>, or
    /// <c>Every</c>, any of the three set twice, and a loop name that breaks the id rule, that is longer than 64
    /// characters with its prefixes, that a position has, that another loop has, or that is the prefix of a <c>Use</c>
    /// or an <c>Include</c>.
    /// </para>
    /// <para>
    /// A loop cap is control flow: the loop ends and the run goes on. The agent's <c>MaxNodeExecutions</c> limit is a
    /// guard rail: it counts every node execution of every pass, and a run that would pass it fails.
    /// </para>
    /// </remarks>
    /// <param name="body">Adds the body's steps, then its <c>Until</c>, <c>MaxIterations</c>, and <c>Every</c>.</param>
    /// <param name="name">The loop's name, or null for the name its first position gives.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="body"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;ResearchState&gt;.Create("research")
    ///     .Then&lt;PlanNode&gt;()
    ///     .Repeat(loop =&gt; loop                          // loop "search-loop"
    ///         .Then&lt;SearchNode&gt;()
    ///         .Then&lt;EvaluateNode&gt;()
    ///         .Until(s =&gt; s.IsSufficient)
    ///         .MaxIterations(10))
    ///     .Then&lt;GenerateReportNode&gt;()
    ///     .Build();
    /// // History when the second evaluation is sufficient:
    /// // plan, search, evaluate, search, evaluate, generate-report.
    ///
    /// AgentGraph&lt;ShipmentState&gt;.Create("shipment-watch")
    ///     .Repeat(poll =&gt; poll
    ///         .Then&lt;CheckShipmentNode&gt;()
    ///         .Until(s =&gt; s.Status == "delivered")
    ///         .MaxIterations(24)
    ///         .Every(TimeSpan.FromHours(1)))
    ///     .Branch(branch =&gt; branch
    ///         .When(s =&gt; s.Status != "delivered")
    ///             .Fail(s =&gt; $"order {s.OrderId}: not delivered"))
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Repeat(Action<AgentLoop<TState>> body, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var loop = new AgentLoop<TState>();
        body(loop);
        Add(new RepeatConstruct<TState>(loop, name));
        return (TChain)this;
    }
}
