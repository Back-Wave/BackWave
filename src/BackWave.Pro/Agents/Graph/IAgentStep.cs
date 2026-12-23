namespace BackWave.Pro.Agents;

/// <summary>
/// A step of an <see cref="AgentGraph{TState}"/>: reusable node code that takes the agent's state and returns
/// its new state. A step never names what runs after it. The graph decides that from the state the step
/// returns, so one step can run in several graphs, or twice in one graph under two names.
/// </summary>
/// <remarks>
/// A step resolves from DI once per attempt, like an <see cref="AgentAttribute"/> class, and gets its
/// dependencies through its constructor. <c>UseAgents(a =&gt; a.Add&lt;TAgent&gt;(...))</c> registers every
/// step of the agent's graph as scoped, unless the app registered it first. An attempt that throws is retried,
/// like an attempt of any node, so a step must be safe to run again for the same execution: key any external
/// write by <see cref="AgentContext.ExecutionId"/>.
/// </remarks>
/// <typeparam name="TState">The agent's state type.</typeparam>
/// <example>
/// <code>
/// public sealed class AnalyzeTicketNode(IClassifier classifier) : IAgentStep&lt;SupportState&gt;
/// {
///     public async ValueTask&lt;SupportState&gt; RunAsync(SupportState state, AgentContext context)
///         =&gt; state with { Severity = await classifier.SeverityAsync(state.Ticket, context.CancellationToken) };
/// }
/// </code>
/// </example>
public interface IAgentStep<TState>
{
    /// <summary>Runs the step over <paramref name="state"/> and returns the agent's new state.</summary>
    /// <param name="state">The state the run committed before this step.</param>
    /// <param name="context">The run, the node execution, the attempt, and the cancellation token of this attempt.</param>
    /// <returns>The new state. The run commits it, and the graph routes over the committed copy. A null return fails the run, or only its branch when the step runs as a branch of a parallel block.</returns>
    ValueTask<TState> RunAsync(TState state, AgentContext context);
}
