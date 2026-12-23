using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a node decided: the closed set of eight results. A node returns <see cref="Continue"/> to run
/// another node with new state, <see cref="FanOut"/> to run named branches in parallel and then a join
/// node, <see cref="Delay"/> to run the next node later, <see cref="Suspend"/> to wait for a signal,
/// <see cref="Effect"/> to propose a governed effect, <see cref="StartChild"/> to start a child run and wait for
/// it, <see cref="Complete"/> to end the run with its final state, or <see cref="Fail"/> to end the run as failed. Inside an agent class, use the generated
/// <c>Next.&lt;Node&gt;(state)</c>, <c>FanOut(...)</c>, <c>Delay(...)</c>, <c>Suspend.For&lt;TSignal&gt;(...)</c>,
/// <c>Effect(state, effect, then: Next.&lt;Node&gt;)</c>, <c>StartChild&lt;TChild, TChildState&gt;(state, child, then: Next.&lt;Node&gt;)</c>,
/// <c>Complete(state)</c>, and <c>Fail(reason)</c> rather than these constructors.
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

        /// <summary>Continues with a graph's committed state, whose bytes the slot commits as they are.</summary>
        internal Continue(string node, Committed<TState> committed)
            : this(node, committed.State) => Serialized = committed.Bytes;

        /// <summary>The state the next node receives.</summary>
        public TState State { get; } = state;

        /// <summary>The loop passes the next node reads from <see cref="AgentContext.Cursor"/>.</summary>
        internal RouteCursor Cursor { get; init; }

        /// <summary>The bytes of <see cref="State"/>, when a graph routed over a copy of them.</summary>
        internal byte[]? Serialized { get; }
    }

    /// <summary>End the run as completed, with <see cref="State"/> as its final state.</summary>
    /// <param name="state">The run's final state.</param>
    public sealed class Complete(TState state) : NodeResult<TState>
    {
        /// <summary>Completes with a graph's committed state, whose bytes the slot commits as they are.</summary>
        internal Complete(Committed<TState> committed)
            : this(committed.State) => Serialized = committed.Bytes;

        /// <summary>The run's final state.</summary>
        public TState State { get; } = state;

        /// <summary>The bytes of <see cref="State"/>, when a graph routed over a copy of them.</summary>
        internal byte[]? Serialized { get; }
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
        /// <summary>
        /// The most branches one fan-out can run: one fewer than the default <c>MaxParentsPerJob</c> of a store, because
        /// the join waits on the slot that forked the branches as well as on every branch.
        /// </summary>
        public const int MaxBranches = 15;

        /// <summary>The longest branch name, in characters.</summary>
        public const int MaxBranchNameLength = 64;

        /// <summary>Creates a fan-out.</summary>
        /// <param name="branches">
        /// Each branch's unique name, 1 to <see cref="MaxBranchNameLength"/> characters, and the node and state it starts with.
        /// </param>
        /// <param name="then">The join node, and the state it receives with the branch outcomes.</param>
        /// <exception cref="ArgumentException">
        /// There are no branches or more than <see cref="MaxBranches"/>, a name is empty or too long, a branch has no
        /// start, two branches share a name, or there is no join node. When a node builds such a fan-out, the run fails
        /// at once, with no retry, so a node that makes one branch per item of its input caps the items at
        /// <see cref="MaxBranches"/> itself.
        /// </exception>
        public FanOut(IEnumerable<(string Name, Continue Start)> branches, Continue then)
        {
            if (then is null)
            {
                throw new InvalidNodeResultException("A fan-out joins at no node. Join at one with Next.<Node>(state).", nameof(then));
            }
            var byName = new Dictionary<string, Continue>(StringComparer.Ordinal);
            foreach (var (name, start) in branches ?? [])
            {
                if (string.IsNullOrEmpty(name) || name.Length > MaxBranchNameLength)
                {
                    throw new InvalidNodeResultException($"A branch name is 1 to {MaxBranchNameLength} characters; got '{name}'.", nameof(branches));
                }
                if (start is null)
                {
                    throw new InvalidNodeResultException($"Branch '{name}' starts with no node. Start each branch with Next.<Node>(state).", nameof(branches));
                }
                if (start.Cursor != RouteCursor.Empty)
                {
                    throw new InvalidNodeResultException($"Branch '{name}' carries the loop cursor {start.Cursor}, but a branch runs one node and ends.", nameof(branches));
                }
                if (!byName.TryAdd(name, start))
                {
                    throw new InvalidNodeResultException($"Two branches of a fan-out are named '{name}'. A branch name must be unique.", nameof(branches));
                }
            }
            if (byName.Count is 0 or > MaxBranches)
            {
                throw new InvalidNodeResultException($"A fan-out runs 1 to {MaxBranches} branches, not {byName.Count}.", nameof(branches));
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
        /// <exception cref="ArgumentException">
        /// <paramref name="delay"/> is negative, or there is no node to run. When a node builds such a delay, the run fails
        /// at once, with no retry.
        /// </exception>
        public Delay(TimeSpan delay, Continue then)
        {
            if (delay < TimeSpan.Zero)
            {
                throw new InvalidNodeResultException(
                    $"A delay is zero or more, not {delay}. To run at an instant that may have passed, pass a DateTimeOffset.", nameof(delay));
            }
            For = delay;
            Then = RunsANode(then);
        }

        /// <summary>Run <paramref name="then"/> at <paramref name="until"/>.</summary>
        /// <param name="until">When to run it. An instant in the past runs it at once.</param>
        /// <param name="then">The node to run, and its state.</param>
        /// <exception cref="ArgumentException">
        /// There is no node to run. When a node builds such a delay, the run fails at once, with no retry.
        /// </exception>
        public Delay(DateTimeOffset until, Continue then)
        {
            Until = until;
            Then = RunsANode(then);
        }

        /// <summary>How long to wait, when the delay was given as a duration.</summary>
        public TimeSpan? For { get; }

        /// <summary>When to run, when the delay was given as an instant.</summary>
        public DateTimeOffset? Until { get; }

        /// <summary>The node to run after the delay, and its state.</summary>
        public Continue Then { get; }

        private static Continue RunsANode(Continue? then)
            => then ?? throw new InvalidNodeResultException("A delay runs no node after it. Run one with Next.<Node>(state).", nameof(then));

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
        /// <exception cref="ArgumentException">
        /// <paramref name="timeout"/> is negative, or the name of <typeparamref name="TSignal"/> starts with
        /// <c>approval:</c> or <c>child:</c>, which BackWave Agents reserves for its own signals. When a node builds
        /// such a wait, the run fails at once, with no retry.
        /// </exception>
        public static Suspend For<TSignal>(TState state, TimeSpan? timeout = null)
            where TSignal : class, IAgentSignal
        {
            if (timeout < TimeSpan.Zero)
            {
                throw new InvalidNodeResultException($"A signal timeout is zero or more, not {timeout}.", nameof(timeout));
            }
            var name = TSignal.SignalName;
            if (ReservedSignalNames.Refusal(typeof(TSignal), name) is { } refusal)
            {
                throw new InvalidNodeResultException(refusal);
            }
            return new Suspend(name, state, timeout);
        }

        internal DateTimeOffset? DeadlineAt(DateTimeOffset now)
            => Timeout is { } wait ? (wait > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + wait) : null;
    }

    /// <summary>
    /// Start a child run of another agent, then wait for it to end and run <see cref="Then"/>. The child is a run of
    /// its own: it starts with the start checks and a fresh read of the controls, inherits this run's principal,
    /// subject, and scope attributes, may add attributes but never change one, and draws on this run's budgets as
    /// well as its own. It may use a capability only when its own agent and every run above it declare it, and
    /// the controls take it away from none of them. A cancel, disable, quarantine, or revoke of this run, or of the
    /// execution that waits on the child, reaches the child too; a disable or quarantine at the child's start holds
    /// this run until it is lifted, and a cancel there refuses the child. A drain of this run stops new work only:
    /// this run ends drained at the slot that waits, and the child it started runs on to its own end. <see cref="Then"/> reads how the child ended with <see cref="AgentContext.Child{TChildState}"/>:
    /// completed, failed, or cancelled. A child that fails never fails this run; the node decides. Inside an agent
    /// class, use the generated <c>StartChild&lt;TChild, TChildState&gt;(state, child, then: Next.&lt;Node&gt;)</c>.
    /// </summary>
    public sealed class StartChild : NodeResult<TState>
    {
        /// <summary>The most runs a chain of child runs holds, the first run included.</summary>
        public const int MaxDepth = 8;

        private StartChild(Type agent, Func<RegisteredAgent, byte[]> serialize, ScopeAttributes attributes, Continue? then)
        {
            Agent = agent;
            Serialize = serialize;
            Attributes = attributes;
            Then = then ?? throw new InvalidNodeResultException("A child run runs no node after it. Run one with then: Next.<Node>.", nameof(then));
        }

        /// <summary>The agent class the child runs.</summary>
        public Type Agent { get; }

        /// <summary>The scope attributes the child adds to this run's.</summary>
        public ScopeAttributes Attributes { get; }

        /// <summary>The node to run once the child has ended, and its state.</summary>
        public Continue Then { get; }

        internal Func<RegisteredAgent, byte[]> Serialize { get; }

        /// <summary>This child start with <paramref name="then"/> as the node to run once the child has ended.</summary>
        internal StartChild With(Continue then) => new(Agent, Serialize, Attributes, then);

        /// <summary>Starts a run of <typeparamref name="TChild"/> with <paramref name="state"/>, then runs <paramref name="then"/> once it ends.</summary>
        /// <typeparam name="TChild">A registered agent class.</typeparam>
        /// <typeparam name="TChildState">The child agent's state type.</typeparam>
        /// <param name="state">The state the child's start node receives.</param>
        /// <param name="then">The node to run once the child has ended, and its state.</param>
        /// <param name="attributes">
        /// Scope attributes the child adds to this run's, or null for none. A key this run holds must keep its
        /// value, and the child holds at most <see cref="ScopeAttributes.MaxPairs"/> pairs; otherwise this run fails
        /// at once, with no retry, and no child starts.
        /// </param>
        /// <returns>The result.</returns>
        public static StartChild Of<TChild, TChildState>(TChildState state, Continue then, ScopeAttributes? attributes = null)
            where TChild : IAgent<TChildState>
            => new(
                typeof(TChild),
                agent => agent is RegisteredAgent<TChildState> child
                    ? child.Serialize(state)
                    : throw new InvalidNodeResultException($"Agent {typeof(TChild).Name} does not keep its state as {typeof(TChildState).Name}."),
                attributes ?? ScopeAttributes.Empty,
                then);
    }

    /// <summary>
    /// Propose a governed effect, then run <see cref="Then"/>. The node never does the effect: a governed step
    /// parses the proposal, checks the controls, the agent's capabilities, and the policies, records the
    /// decision, and dispatches it when it is allowed. <see cref="Then"/> reads how it ended with
    /// <see cref="AgentContext.Outcome{TResult}"/>. Inside an agent class, use the generated
    /// <c>Effect(state, effect, then: Next.&lt;Node&gt;)</c>.
    /// </summary>
    public sealed class Effect : NodeResult<TState>
    {
        private readonly Func<JsonSerializerOptions, JsonElement> _parameters;

        private Effect(string name, Func<JsonSerializerOptions, JsonElement> parameters, Continue? then)
        {
            Name = name;
            _parameters = parameters;
            Then = then ?? throw new InvalidNodeResultException("An effect runs no node after it. Run one with then: Next.<Node>.", nameof(then));
        }

        /// <summary>The effect's name.</summary>
        public string Name { get; }

        /// <summary>The node to run after the effect is decided, and its state.</summary>
        public Continue Then { get; }

        /// <summary>Proposes <paramref name="effect"/>, then runs <paramref name="then"/>.</summary>
        /// <typeparam name="TEffect">An <see cref="EffectAttribute"/> record.</typeparam>
        /// <param name="effect">The effect.</param>
        /// <param name="then">The node to run after it, and its state.</param>
        /// <returns>The result.</returns>
        public static Effect Propose<TEffect>(TEffect effect, Continue then)
            where TEffect : class, IEffectContract
        {
            if (effect is null)
            {
                throw new InvalidNodeResultException("A node proposes an effect, not null.", nameof(effect));
            }
            return new Effect(
                TEffect.EffectName,
                options => JsonSerializer.SerializeToElement(effect, StrictJson.TypeInfo<TEffect>(options) ?? throw new InvalidOperationException(
                    $"Effect {typeof(TEffect).Name} is not in the agent's JsonSerializerContext. Add [JsonSerializable(typeof({typeof(TEffect).Name}))] to it.")),
                then);
        }

        /// <summary>Proposes the effect <paramref name="proposal"/> names, with its raw parameters, then runs <paramref name="then"/>.</summary>
        /// <param name="proposal">The effect's name and parameters.</param>
        /// <param name="then">The node to run after it, and its state.</param>
        /// <returns>The result.</returns>
        public static Effect Propose(Proposal proposal, Continue then)
        {
            if (proposal is null)
            {
                throw new InvalidNodeResultException("A node proposes an effect, not null.", nameof(proposal));
            }
            return new Effect(proposal.Effect, _ => proposal.Parameters, then);
        }

        /// <summary>The effect's parameters, a typed effect serialized with <paramref name="strict"/>.</summary>
        internal JsonElement Parameters(JsonSerializerOptions strict) => _parameters(strict);

        /// <summary>This proposal with <paramref name="then"/> as the node to run after the effect is decided.</summary>
        internal Effect With(Continue then) => new(Name, _parameters, then);
    }
}

/// <summary>A node result that can never run. A node that returns or builds one fails the run with <see cref="Reason"/>, with no retry.</summary>
internal sealed class InvalidNodeResultException(string reason, string? paramName = null) : ArgumentException(reason, paramName)
{
    public string Reason { get; } = reason;
}
