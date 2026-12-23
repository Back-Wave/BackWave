namespace BackWave.Pro.Agents;

/// <summary>
/// The join of a parallel block in an <see cref="AgentGraph{TState}"/>: reusable node code that runs once every
/// branch of the block has ended, reads how each one ended, and returns the agent's new state. Like a step, a
/// join never names what runs after it. The graph goes on after the block.
/// </summary>
/// <remarks>
/// A join resolves from DI once per attempt, like a step, and gets its dependencies through its constructor.
/// <c>UseAgents(a =&gt; a.Add&lt;TAgent&gt;(...))</c> registers it as scoped, unless the app registered it first.
/// An attempt that throws is retried, so a join must be safe to run again for the same execution: key any
/// external write by <see cref="AgentContext.ExecutionId"/>. A failed or skipped branch never fails the run by
/// itself. The join decides, and it can end the run with a <c>Branch</c> after the block.
/// </remarks>
/// <typeparam name="TState">The agent's state type, which every step and join takes and returns.</typeparam>
/// <example>
/// <code>
/// public sealed class MergeFindingsNode : IAgentJoin&lt;ResearchState&gt;
/// {
///     public ValueTask&lt;ResearchState&gt; JoinAsync(
///         ResearchState state, IReadOnlyDictionary&lt;string, BranchOutcome&lt;ResearchState&gt;&gt; branches, AgentContext context)
///         =&gt; ValueTask.FromResult(state with
///         {
///             Findings = [.. branches.Values.OfType&lt;BranchOutcome&lt;ResearchState&gt;.Completed&gt;().SelectMany(b =&gt; b.State.Findings)],
///             Missing = [.. branches.Where(b =&gt; b.Value is not BranchOutcome&lt;ResearchState&gt;.Completed).Select(b =&gt; b.Key)],
///         });
/// }
/// </code>
/// </example>
public interface IAgentJoin<TState>
{
    /// <summary>Joins the branches of the parallel block and returns the agent's new state.</summary>
    /// <param name="state">
    /// The state the run committed before the block, which every branch started from. A branch's changes are
    /// only in its outcome in <paramref name="branches"/>.
    /// </param>
    /// <param name="branches">
    /// How each branch ended, by its position id: <see cref="BranchOutcome{TState}.Completed"/> with the state its
    /// step returned, <see cref="BranchOutcome{TState}.Failed"/> with the reason when its step kept throwing until
    /// its attempts ran out, returned null, or did not run because a deploy removed its position first, or
    /// <see cref="BranchOutcome{TState}.Skipped"/> when it was cancelled before its step finished. It holds every branch of the block.
    /// </param>
    /// <param name="context">The run, the node execution, the attempt, and the cancellation token of this attempt.</param>
    /// <returns>The new state. The run commits it, and the graph routes over the committed copy. A null return fails the run.</returns>
    ValueTask<TState> JoinAsync(TState state, IReadOnlyDictionary<string, BranchOutcome<TState>> branches, AgentContext context);
}
