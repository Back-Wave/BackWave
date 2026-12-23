using System.Runtime.CompilerServices;

namespace BackWave.Pro.Agents;

/// <summary>
/// Adds the arms of a <see cref="AgentChain{TState, TChain}.Branch"/>, in the order the route tries them.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public sealed class AgentBranchBuilder<TState>
{
    internal AgentBranchBuilder()
    {
    }

    internal List<AgentBranchArm<TState>> Arms { get; } = [];

    /// <summary>
    /// Starts an arm that the route takes when <paramref name="condition"/> holds and no arm before it held.
    /// </summary>
    /// <param name="condition">
    /// A pure function of the state: it reads only the state it is given and returns the same answer for the same
    /// state. It reads a fresh copy of the state the run commits.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="label">
    /// The arm's name in messages and on its edge in the agent's topology chart, as written. Null for the text of
    /// <paramref name="condition"/>, with each run of white space as one space, so reindenting the code does not
    /// change the chart. A line break inside the condition, such as before <c>.Any(...)</c>, still reads as a
    /// space. Pass a short name when the condition is long, or to keep the chart fixed.
    /// </param>
    /// <param name="conditionText">The text of <paramref name="condition"/>. The compiler fills it; do not pass it.</param>
    /// <returns>The new arm, to add steps to.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="condition"/> is null.</exception>
    /// <example>
    /// <code>
    /// .Branch(branch =&gt; branch
    ///     .When(s =&gt; s.RequiresRefund, label: "refund")
    ///         .Then&lt;IssueRefundNode&gt;())
    /// </code>
    /// </example>
    public AgentBranchArm<TState> When(
        [AgentRoute] Func<TState, bool> condition, string? label = null, [CallerArgumentExpression(nameof(condition))] string? conditionText = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return Start(condition, !string.IsNullOrWhiteSpace(label) ? label : GraphRoutes.OneLine(conditionText) is { Length: > 0 } text ? text : "when");
    }

    /// <summary>
    /// Starts the arm that the route takes when no arm before it held. Put it last: <c>Build</c> refuses an arm
    /// after it, or a second <c>Otherwise()</c>. Without it, such a state goes on past the branch.
    /// </summary>
    /// <returns>The new arm, to add steps to.</returns>
    public AgentBranchArm<TState> Otherwise() => Start(null, "otherwise");

    private AgentBranchArm<TState> Start(Func<TState, bool>? condition, string label)
    {
        var arm = new AgentBranchArm<TState>(this, condition, label);
        Arms.Add(arm);
        return arm;
    }
}

/// <summary>
/// One arm of a <see cref="AgentChain{TState, TChain}.Branch"/>: a chain that runs when the route takes the arm.
/// It goes on after the branch when it ends, unless it ends the run with <see cref="Complete"/> or
/// <see cref="Fail"/>. <see cref="When"/> and <see cref="Otherwise"/> start the next arm.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public sealed class AgentBranchArm<TState> : AgentChain<TState, AgentBranchArm<TState>>
{
    private readonly AgentBranchBuilder<TState> _branch;

    internal AgentBranchArm(AgentBranchBuilder<TState> branch, Func<TState, bool>? condition, string label)
    {
        _branch = branch;
        Condition = condition;
        Label = label;
        End = new(Constructs);
    }

    /// <summary>The arm's condition, or null for the <c>Otherwise()</c> arm.</summary>
    internal Func<TState, bool>? Condition { get; }

    internal string Label { get; }

    internal ChainEnd<TState> End { get; }

    /// <summary>
    /// Ends this arm and starts the next one, which the route takes when <paramref name="condition"/> holds and
    /// no arm before it held.
    /// </summary>
    /// <param name="condition">
    /// A pure function of the state, over a fresh copy of the state the run commits.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="label">
    /// The arm's name in messages and in the chart, as written, or null for the text of <paramref name="condition"/>
    /// with each run of white space as one space.
    /// </param>
    /// <param name="conditionText">The text of <paramref name="condition"/>. The compiler fills it; do not pass it.</param>
    /// <returns>The new arm, to add steps to.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="condition"/> is null.</exception>
    public AgentBranchArm<TState> When(
        [AgentRoute] Func<TState, bool> condition, string? label = null, [CallerArgumentExpression(nameof(condition))] string? conditionText = null)
        => _branch.When(condition, label, conditionText);

    /// <summary>Ends this arm and starts the last one, which the route takes when no arm before it held.</summary>
    /// <returns>The new arm, to add steps to.</returns>
    public AgentBranchArm<TState> Otherwise() => _branch.Otherwise();

    /// <summary>
    /// Ends the run as completed when the route takes this arm, with the state the last position committed.
    /// Nothing after the branch runs.
    /// </summary>
    /// <returns>The branch, to start the next arm.</returns>
    public AgentBranchBuilder<TState> Complete()
    {
        End.Complete();
        return _branch;
    }

    /// <summary>
    /// Ends the run as failed when the route takes this arm. Nothing after the branch runs.
    /// </summary>
    /// <param name="reason">
    /// Gives the run's failure reason from the state. A pure function of the state, like a condition.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <returns>The branch, to start the next arm.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is null.</exception>
    /// <example>
    /// <code>
    /// .Branch(branch =&gt; branch
    ///     .When(s =&gt; s.Status != "delivered")
    ///         .Fail(s =&gt; $"order {s.OrderId}: not delivered"))
    /// </code>
    /// </example>
    public AgentBranchBuilder<TState> Fail([AgentRoute] Func<TState, string> reason)
    {
        End.Fail(reason);
        return _branch;
    }

    internal string Describe() => Condition is null ? "Otherwise()" : $"When({Label})";

    private protected override void Add(GraphConstruct<TState> construct)
    {
        End.Adding();
        base.Add(construct);
    }
}
