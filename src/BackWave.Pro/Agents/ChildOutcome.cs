namespace BackWave.Pro.Agents;

/// <summary>How a child run ended, as the node after <see cref="NodeResult{TState}.StartChild"/> reads it.</summary>
/// <typeparam name="TChildState">The child agent's state type.</typeparam>
public abstract class ChildOutcome<TChildState>
{
    private ChildOutcome(Guid runId) => RunId = runId;

    /// <summary>The child run's id.</summary>
    public Guid RunId { get; }

    /// <summary>A node of the child completed it, with <see cref="State"/>.</summary>
    public sealed class Completed : ChildOutcome<TChildState>
    {
        internal Completed(Guid runId, TChildState state)
            : base(runId) => State = state;

        /// <summary>The child's final state.</summary>
        public TChildState State { get; }
    }

    /// <summary>
    /// A node of the child failed it, a node kept failing until its attempts ran out, the child passed one of
    /// its limits, or the child was purged before its end reached this run.
    /// </summary>
    public sealed class Failed : ChildOutcome<TChildState>
    {
        internal Failed(Guid runId, string reason)
            : base(runId) => Reason = reason;

        /// <summary>Why the child failed.</summary>
        public string Reason { get; }
    }

    /// <summary>
    /// The child was cancelled or drained before it completed, or a cancel refused its start, so it never ran.
    /// </summary>
    public sealed class Cancelled : ChildOutcome<TChildState>
    {
        internal Cancelled(Guid runId, string reason)
            : base(runId) => Reason = reason;

        /// <summary>Why the child did not complete.</summary>
        public string Reason { get; }
    }
}
