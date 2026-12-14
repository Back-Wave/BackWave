namespace BackWave.Pro.Agents;

/// <summary>
/// What a node decided: the closed set of eight results. A node returns <see cref="Continue"/> to run
/// another node with new state, <see cref="FanOut"/> to run named branches in parallel and then a join
/// node, <see cref="Delay"/> to run the next node later, <see cref="Suspend"/> to wait for a signal,
/// <see cref="Complete"/> to end the run with its final state, or <see cref="Fail"/> to end the run as
/// failed. Inside an agent class, use the generated <c>Next.&lt;Node&gt;(state)</c>, <c>FanOut(...)</c>,
/// <c>Delay(...)</c>, <c>Suspend.For&lt;TSignal&gt;(...)</c>, <c>Complete(state)</c>, and
/// <c>Fail(reason)</c> rather than these constructors. <see cref="StartChild"/> and <see cref="Effect"/>
/// are not supported yet and cannot be created.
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

    /// <summary>
    /// Run named branches in parallel, then <see cref="Then"/> once every branch has ended. Each branch runs
    /// one node, which completes or fails the branch. The join node reads every branch's outcome with
    /// <see cref="AgentContext.Branches{TState}"/>, and the run goes on from the join node's result.
    /// </summary>
    public sealed class FanOut : NodeResult<TState>
    {
        /// <summary>The most branches one fan-out can run.</summary>
        public const int MaxBranches = 16;

        /// <summary>The longest branch name, in characters.</summary>
        public const int MaxBranchNameLength = 64;

        /// <summary>Creates a fan-out.</summary>
        /// <param name="branches">
        /// Each branch's unique name, 1 to <see cref="MaxBranchNameLength"/> characters, and the node and state it starts with.
        /// </param>
        /// <param name="then">The join node, and the state it receives with the branch outcomes.</param>
        /// <exception cref="ArgumentException">
        /// There are no branches or more than <see cref="MaxBranches"/>, a name is empty or too long, a branch has no
        /// start, or two branches share a name. When a node builds such a fan-out, the run fails at once, with no retry,
        /// so a node that makes one branch per item of its input caps the items at <see cref="MaxBranches"/> itself.
        /// </exception>
        public FanOut(IEnumerable<(string Name, Continue Start)> branches, Continue then)
        {
            ArgumentNullException.ThrowIfNull(branches);
            ArgumentNullException.ThrowIfNull(then);
            var byName = new Dictionary<string, Continue>(StringComparer.Ordinal);
            foreach (var (name, start) in branches)
            {
                if (string.IsNullOrEmpty(name) || name.Length > MaxBranchNameLength)
                {
                    throw new InvalidFanOutException($"A branch name is 1 to {MaxBranchNameLength} characters; got '{name}'.");
                }
                if (start is null)
                {
                    throw new InvalidFanOutException($"Branch '{name}' starts with no node. Start each branch with Next.<Node>(state).");
                }
                if (!byName.TryAdd(name, start))
                {
                    throw new InvalidFanOutException($"Two branches of a fan-out are named '{name}'. A branch name must be unique.");
                }
            }
            if (byName.Count is 0 or > MaxBranches)
            {
                throw new InvalidFanOutException($"A fan-out runs 1 to {MaxBranches} branches, not {byName.Count}.");
            }
            Branches = byName;
            Then = then;
        }

        /// <summary>Each branch's start, by branch name.</summary>
        public IReadOnlyDictionary<string, Continue> Branches { get; }

        /// <summary>The join node and its state.</summary>
        public Continue Then { get; }
    }

    /// <summary>Run <see cref="Then"/> after a delay. The run reads Waiting until then and needs no worker.</summary>
    public sealed class Delay : NodeResult<TState>
    {
        /// <summary>Run <paramref name="then"/> once <paramref name="delay"/> has passed from now.</summary>
        /// <param name="delay">How long to wait, zero or more.</param>
        /// <param name="then">The node to run after the delay, and its state.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
        public Delay(TimeSpan delay, Continue then)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
            ArgumentNullException.ThrowIfNull(then);
            For = delay;
            Then = then;
        }

        /// <summary>Run <paramref name="then"/> at <paramref name="until"/>.</summary>
        /// <param name="until">When to run it. An instant in the past runs it at once.</param>
        /// <param name="then">The node to run, and its state.</param>
        public Delay(DateTimeOffset until, Continue then)
        {
            ArgumentNullException.ThrowIfNull(then);
            Until = until;
            Then = then;
        }

        /// <summary>How long to wait, when the delay was given as a duration.</summary>
        public TimeSpan? For { get; }

        /// <summary>When to run, when the delay was given as an instant.</summary>
        public DateTimeOffset? Until { get; }

        /// <summary>The node to run after the delay, and its state.</summary>
        public Continue Then { get; }

        internal DateTimeOffset DueAt(DateTimeOffset now)
            => Until ?? (For!.Value > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + For.Value);
    }

    /// <summary>
    /// Wait for a signal of one type, then run the same node again with <see cref="State"/>. The node reads
    /// the signal with <see cref="AgentContext.Signal{TSignal}"/>, or sees <see cref="AgentContext.TimedOut"/>
    /// when the timeout passed first. The run reads Waiting until then and needs no worker. A signal posted
    /// before the run suspends waits in its inbox and is taken at once. Inside an agent class, use the
    /// generated <c>Suspend.For&lt;TSignal&gt;(state, timeout)</c>.
    /// </summary>
    public sealed class Suspend : NodeResult<TState>
    {
        private Suspend(string waitKey, TState state, TimeSpan? timeout)
        {
            WaitKey = waitKey;
            State = state;
            Timeout = timeout;
        }

        /// <summary>The name of the signal the run waits for.</summary>
        public string WaitKey { get; }

        /// <summary>The state the node receives when it runs again.</summary>
        public TState State { get; }

        /// <summary>How long to wait for the signal, or null to wait until it comes.</summary>
        public TimeSpan? Timeout { get; }

        /// <summary>Waits for a <typeparamref name="TSignal"/>, then runs the same node again with <paramref name="state"/>.</summary>
        /// <typeparam name="TSignal">An <see cref="AgentSignalAttribute"/> record.</typeparam>
        /// <param name="state">The state the node receives when it runs again.</param>
        /// <param name="timeout">How long to wait, zero or more, or null to wait until the signal comes.</param>
        /// <returns>The result.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative.</exception>
        public static Suspend For<TSignal>(TState state, TimeSpan? timeout = null)
            where TSignal : class, IAgentSignal
        {
            if (timeout is { } wait)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(timeout));
            }
            return new Suspend(TSignal.SignalName, state, timeout);
        }

        internal DateTimeOffset? DeadlineAt(DateTimeOffset now)
            => Timeout is { } wait ? (wait > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + wait) : null;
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

/// <summary>A fan-out that can never run. A node that builds one fails the run with <see cref="Reason"/>, with no retry.</summary>
internal sealed class InvalidFanOutException(string reason) : ArgumentException(reason, "branches")
{
    public string Reason { get; } = reason;
}
