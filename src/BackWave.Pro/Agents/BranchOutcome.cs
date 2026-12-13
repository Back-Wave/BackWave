namespace BackWave.Pro.Agents;

/// <summary>How one branch of a fan-out ended, as its join node reads it.</summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
public abstract class BranchOutcome<TState>
{
    private BranchOutcome()
    {
    }

    /// <summary>The branch's node completed, with <see cref="State"/>.</summary>
    public sealed class Completed : BranchOutcome<TState>
    {
        internal Completed(TState state) => State = state;

        /// <summary>The state the branch's node completed with.</summary>
        public TState State { get; }
    }

    /// <summary>The branch's node failed, or its slot kept failing until its attempts ran out.</summary>
    public sealed class Failed : BranchOutcome<TState>
    {
        internal Failed(string reason) => Reason = reason;

        /// <summary>Why the branch failed.</summary>
        public string Reason { get; }
    }

    /// <summary>The branch was cancelled, so its node did not finish.</summary>
    public sealed class Skipped : BranchOutcome<TState>
    {
        internal Skipped()
        {
        }
    }
}
