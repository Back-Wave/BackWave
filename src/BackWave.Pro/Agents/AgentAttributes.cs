namespace BackWave.Pro.Agents;

/// <summary>
/// Marks a <c>partial</c> class as a BackWave agent definition. Its <see cref="AgentNodeAttribute"/>
/// methods are the agent's nodes. The source generator adds a typed <c>Next.&lt;Node&gt;(state)</c> for
/// every node, the <c>Complete(state)</c> and <c>Fail(reason)</c> results, and the definition that
/// <c>UseAgents</c> registers. The class gets its dependencies through its constructor, like a job handler.
/// </summary>
/// <param name="name">
/// The agent's stable identity in storage. Every run records it, so renaming the class never changes it.
/// </param>
/// <example>
/// <code>
/// [Agent("research", Version = 2, Requires = ["payments.refund"])]
/// public partial class ResearchAgent(IResearcher researcher)
/// {
///     [AgentNode(Start = true)]
///     public NodeResult&lt;ResearchState&gt; Plan(ResearchState state) =&gt; Next.Search(state);
///
///     [AgentNode]
///     public async Task&lt;NodeResult&lt;ResearchState&gt;&gt; Search(ResearchState state, AgentContext context)
///     {
///         var found = await researcher.SearchAsync(state.Objective, context.CancellationToken);
///         return Complete(state with { Findings = found });
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AgentAttribute(string name) : Attribute
{
    /// <summary>The agent's stable identity in storage.</summary>
    public string Name { get; } = name;

    /// <summary>The definition version every new run records. Defaults to 1.</summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// The capabilities the agent may use: its ceiling. A governed effect that requires a capability outside
    /// this set is denied. Every run records them at its start, so a control at one capability finds the runs
    /// that may use it. Each is 1 to 128 visible ASCII characters, with no space.
    /// </summary>
    public string[] Requires { get; set; } = [];
}

/// <summary>
/// Marks a method of an <see cref="AgentAttribute"/> class as one node of the agent. A node takes the
/// agent's state, and optionally an <see cref="AgentContext"/>, and returns a
/// <see cref="NodeResult{TState}"/>, a <see cref="Task{TResult}"/> of one, or a
/// <see cref="ValueTask{TResult}"/> of one. Every node of an agent takes the same state type. Exactly
/// one node sets <see cref="Start"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class AgentNodeAttribute : Attribute
{
    /// <summary>True for the node a new run starts at.</summary>
    public bool Start { get; set; }
}
