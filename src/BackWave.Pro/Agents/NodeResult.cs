namespace BackWave.Pro.Agents;

/// <summary>
/// What a node decided: the closed set of eight results. A node returns <see cref="Continue"/> to run
/// another node with new state, <see cref="Complete"/> to end the run with its final state, or
/// <see cref="Fail"/> to end the run as failed. Inside an agent class, use the generated
/// <c>Next.&lt;Node&gt;(state)</c>, <c>Complete(state)</c>, and <c>Fail(reason)</c> rather than these
/// constructors. <see cref="FanOut"/>, <see cref="Delay"/>, <see cref="Suspend"/>,
/// <see cref="StartChild"/>, and <see cref="Effect"/> are not supported yet and cannot be created.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public abstract class NodeResult<TState>
{
    private NodeResult()
    {
    }

    /// <summary>Run <see cref="Node"/> next, with <see cref="State"/>.</summary>
    /// <param name="node">The name of the node to run next.</param>
    /// <param name="state">The state the next node receives.</param>
    public sealed class Continue(string node, TState state) : NodeResult<TState>
    {
        /// <summary>The name of the node to run next.</summary>
        public string Node { get; } = node;

        /// <summary>The state the next node receives.</summary>
        public TState State { get; } = state;
    }

    /// <summary>End the run as completed, with <see cref="State"/> as its final state.</summary>
    /// <param name="state">The run's final state.</param>
    public sealed class Complete(TState state) : NodeResult<TState>
    {
        /// <summary>The run's final state.</summary>
        public TState State { get; } = state;
    }

    /// <summary>End the run as failed, for <see cref="Reason"/>.</summary>
    /// <param name="reason">Why the run failed.</param>
    public sealed class Fail(string reason) : NodeResult<TState>
    {
        /// <summary>Why the run failed.</summary>
        public string Reason { get; } = reason;
    }

    /// <summary>Run named branches in parallel and join them. Not supported yet.</summary>
    public sealed class FanOut : NodeResult<TState>
    {
        internal FanOut()
        {
        }
    }

    /// <summary>Run the next node after a delay. Not supported yet.</summary>
    public sealed class Delay : NodeResult<TState>
    {
        internal Delay()
        {
        }
    }

    /// <summary>Wait for a signal. Not supported yet.</summary>
    public sealed class Suspend : NodeResult<TState>
    {
        internal Suspend()
        {
        }
    }

    /// <summary>Start a child run. Not supported yet.</summary>
    public sealed class StartChild : NodeResult<TState>
    {
        internal StartChild()
        {
        }
    }

    /// <summary>Propose a governed effect. Not supported yet.</summary>
    public sealed class Effect : NodeResult<TState>
    {
        internal Effect()
        {
        }
    }
}
