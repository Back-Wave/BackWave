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

    /// <summary>
    /// The definition version every new run records. Defaults to 1. Raise it when a deploy adds, renames, or removes
    /// a node. Each step records the version that routed the run to its node, and a host whose agent lacks that node
    /// decides by it. When a newer version routed the step, the host leaves it for a retry that a host of that version
    /// can take, and the step dead-letters if its attempts run out first. When an older version routed it, the node
    /// was renamed or removed, so the host fails the run at once with the fix. At the same version, the host cannot
    /// tell older code from newer, so the step retries with its normal backoff, and its last attempt fails the run
    /// with the fix. So with the raise, a run parked at a renamed or removed node fails at once, and without it, only
    /// after the step's retries. The raise does not cover the other direction: a host of the older version can still
    /// route a run to a node the newer one removed, so give a renamed or removed node a move with
    /// <see cref="AgentNodeAttribute.MovedFrom"/>, or remove it in a second deploy after no version routes to it.
    /// </summary>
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

    /// <summary>
    /// The names this node had in earlier versions of the agent. A run that an earlier version left at one of
    /// them, such as a run waiting on a signal at a node a deploy renamed, goes on at this node. Without the move,
    /// that run fails at its next step, because the deployed agent has no node of that name: at once when the deploy
    /// raised <see cref="AgentAttribute.Version"/>, and after the step's retries when it did not. During a rolling
    /// deploy, a host of the earlier version can still route runs to the old name, so a node that a deploy renames or
    /// removes needs a move even when no run waits at it. Each name is not empty and is not the name of a node the
    /// agent has, and two nodes cannot move from the same name.
    /// </summary>
    /// <example>
    /// <code>
    /// [Agent("press-release", Version = 2)]
    /// public partial class PressReleaseAgent
    /// {
    ///     [AgentNode(Start = true)]
    ///     public NodeResult&lt;Release&gt; Write(Release state) =&gt; Next.Approve(state);
    ///
    ///     // Version 1 called this node Review. Runs parked at Review go on here.
    ///     [AgentNode(MovedFrom = ["Review"])]
    ///     public NodeResult&lt;Release&gt; Approve(Release state, AgentContext context)
    ///         =&gt; context.Signal&lt;Approval&gt;() is null ? Suspend.For&lt;Approval&gt;(state) : Complete(state);
    /// }
    /// </code>
    /// </example>
    public string[] MovedFrom { get; set; } = [];
}
