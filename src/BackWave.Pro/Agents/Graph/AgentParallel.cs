using System.Diagnostics.CodeAnalysis;

namespace BackWave.Pro.Agents;

/// <summary>
/// Adds the branches and the join of a <see cref="AgentChain{TState, TChain}.Parallel"/> block: each branch with
/// <see cref="Branch{TStep}"/>, then one <see cref="Join{TJoin}"/>.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public sealed class AgentParallelBuilder<TState>
{
    internal AgentParallelBuilder()
    {
    }

    internal List<PositionConstruct<TState>> Branches { get; } = [];

    internal List<PositionConstruct<TState>> Joins { get; } = [];

    internal List<string> BranchesAfterJoin { get; } = [];

    /// <summary>
    /// Adds a branch that runs <typeparamref name="TStep"/> over the state the run committed before the block, in
    /// parallel with the other branches. The branch ends when its step returns, and the join reads the state it
    /// returned. The branch's position id, which is also its name in the join's outcomes and in the run's history,
    /// is <paramref name="name"/>, or else the step type's name in kebab case without one <c>Node</c> or
    /// <c>Step</c> suffix, as for <c>Then</c>: <c>SearchWebNode</c> runs at <c>search-web</c>.
    /// </summary>
    /// <remarks>
    /// A branch runs one step in this version, and only its step: it cannot wait for a signal, propose an
    /// effect, or start a child run. For branch work of several steps, do them in one step's code, or write the
    /// work as an agent of its own and run it as a child run, outside the block. A step that runs in two
    /// branches, or in a branch and at a <c>Then</c>, needs a name at one of them, because every position of a
    /// graph has its own id. A run waits at a position by its id, so to move a position into a block, give the
    /// branch a new id and keep the old position until no run waits at it. A run that reaches a branch outside
    /// its block's fan-out fails, and its reason says so.
    /// </remarks>
    /// <typeparam name="TStep">
    /// The step the branch runs. It resolves from DI once per attempt. <c>UseAgents</c> registers a concrete class
    /// itself; register an interface or an abstract step type with its implementation before <c>UseAgents</c>.
    /// </typeparam>
    /// <param name="name">The branch's position id, or null for the id the step type gives.</param>
    /// <returns>This builder, to add the next branch or the join.</returns>
    /// <example>
    /// <code>
    /// .Parallel(parallel =&gt; parallel
    ///     .Branch&lt;SearchNode&gt;(name: "search-web")
    ///     .Branch&lt;SearchNode&gt;(name: "search-papers")
    ///     .Join&lt;MergeFindingsNode&gt;())
    /// </code>
    /// </example>
    public AgentParallelBuilder<TState> Branch<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStep>(string? name = null)
        where TStep : class, IAgentStep<TState>
    {
        var call = new PositionCall("Branch", typeof(TStep), name);
        if (Joins.Count > 0)
        {
            BranchesAfterJoin.Add(call.ToString());
        }
        Branches.Add(new StepConstruct<TState, TStep>(call));
        return this;
    }

    /// <summary>
    /// Ends the block with the join: a position that runs <typeparamref name="TJoin"/> once every branch has
    /// ended as completed, failed, or skipped, and then goes on with the rest of the chain. Its position id is
    /// <paramref name="name"/>, or else the join type's name in kebab case without one <c>Node</c> or
    /// <c>Step</c> suffix: <c>MergeFindingsNode</c> runs at <c>merge-findings</c>.
    /// </summary>
    /// <remarks>
    /// A run waits at a position by its id, so to turn a position into a join, give the join a new id and keep
    /// the old position until no run waits at it. A run that reaches a join outside its block's fan-out fails,
    /// and its reason says so.
    /// </remarks>
    /// <typeparam name="TJoin">
    /// The join to run. It resolves from DI once per attempt. <c>UseAgents</c> registers a concrete class
    /// itself; register an interface or an abstract join type with its implementation before <c>UseAgents</c>.
    /// </typeparam>
    /// <param name="name">The join's position id, or null for the id the join type gives.</param>
    public void Join<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJoin>(string? name = null)
        where TJoin : class, IAgentJoin<TState>
        => Joins.Add(new JoinConstruct<TState, TJoin>(new PositionCall("Join", typeof(TJoin), name)));
}
