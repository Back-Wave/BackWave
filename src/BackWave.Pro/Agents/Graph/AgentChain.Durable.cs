namespace BackWave.Pro.Agents;

public abstract partial class AgentChain<TState, TChain>
{
    /// <summary>
    /// Waits <paramref name="delay"/> before the next position runs. The run reads Waiting meanwhile and holds no
    /// worker. A delay is part of the route of the position before it, so it adds no position and runs no node:
    /// that position decides what runs next, and the run waits before it runs it. A graph that starts with a delay starts at a
    /// routing position named <c>start</c>, which runs no step.
    /// </summary>
    /// <remarks>
    /// The route decides before the wait, over the state that the position before it committed, and nothing changes
    /// that state while the run waits. So a delay must end at a position on every path:
    /// <see cref="AgentGraph{TState}.Build"/> refuses a delay at the end of the graph, before a branch arm that ends
    /// the run, before another delay, or right before a <c>Parallel(...)</c> block, which fans out without a position
    /// of its own. Put a position, such as a <c>Then&lt;TStep&gt;()</c>, between the delay and what follows.
    /// </remarks>
    /// <param name="delay">How long to wait, zero or more. It counts from the end of the position before it.</param>
    /// <returns>This chain.</returns>
    /// <example>
    /// <code>
    /// AgentGraph&lt;OrderState&gt;.Create("order-follow-up")
    ///     .Then&lt;ShipOrderNode&gt;()
    ///     .Delay(TimeSpan.FromDays(3))
    ///     .Then&lt;AskForReviewNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Delay(TimeSpan delay)
    {
        Add(new DelayConstruct<TState>(delay));
        return (TChain)this;
    }

    /// <summary>
    /// Adds a position that waits for a <typeparamref name="TSignal"/>, folds the signal into the state with
    /// <paramref name="onSignal"/>, and goes on with the rest of the chain. The run reads Waiting meanwhile and
    /// holds no worker. App code posts the signal with <c>IAgentClient.SignalAsync</c>, and a signal posted before
    /// the run reaches the wait is kept and taken at once. When <paramref name="timeout"/> passes first, the run
    /// takes the <paramref name="onTimeout"/> path, or goes on after the wait with the state unchanged when there is no path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The position's id is <paramref name="name"/>, or else the signal type's name in kebab case without one
    /// <c>Node</c> or <c>Step</c> suffix: a wait for <c>EditorReview</c> is at <c>editor-review</c>. Inside a
    /// fragment, the graph puts the fragment's prefix and a <c>/</c> before the id, and the whole id is at most 64
    /// characters. A run that waits stores the id, so treat it like an agent name. A graph that waits twice for one
    /// signal type needs a name at one of the waits. The wait is a position of its own, so the run's history names it
    /// twice: once when it starts to wait, and once when it folds the signal or takes the timeout. Neither run is a step.
    /// </para>
    /// <para>
    /// The fold must be a pure function: it reads only the state and the signal it is given, and returns the new
    /// state. It runs over a fresh copy of the state the run committed, and the route after the wait reads a fresh
    /// copy of the state the fold returns. A fold that throws or returns null fails the run at once, because a
    /// retry over the same state and signal gets the same answer.
    /// Under <c>BackWaveHarness</c>, the fold runs twice, each time over fresh copies of the state and the signal, and
    /// two different answers fail the run.
    /// </para>
    /// <para>
    /// The timeout path is a chain, and every construct works in it. It goes on after the wait when it ends, unless
    /// it ends the run with <see cref="AgentTimeoutPath{TState}.Complete"/> or <see cref="AgentTimeoutPath{TState}.Fail"/>.
    /// <see cref="AgentGraph{TState}.Build"/> refuses a negative timeout, a timeout path with no timeout, an empty
    /// timeout path, and a signal whose name BackWave Agents reserves.
    /// </para>
    /// </remarks>
    /// <typeparam name="TSignal">An <see cref="AgentSignalAttribute"/> record. List it in the agent's <c>JsonSerializerContext</c>.</typeparam>
    /// <param name="timeout">
    /// How long to wait, zero or more, from the moment the run starts to wait. Null waits until the signal comes.
    /// </param>
    /// <param name="onSignal">
    /// Folds the signal into the state: a pure function of the two that returns the new state.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="onTimeout">Adds the steps of the timeout path, or null to go on after the wait when the timeout passes.</param>
    /// <param name="name">The position's id, or null for the id the signal type gives.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="onSignal"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;DraftState&gt;.Create("press-release")
    ///     .Then&lt;WriteDraftNode&gt;()
    ///     .WaitFor&lt;EditorReview&gt;(                             // position "editor-review"
    ///         timeout: TimeSpan.FromDays(2),
    ///         onSignal: (s, review) =&gt; s with { Approved = review.Approved, Notes = review.Notes },
    ///         onTimeout: late =&gt; late.Then&lt;EscalateNode&gt;())
    ///     .Branch(branch =&gt; branch
    ///         .When(s =&gt; s.Approved).Then&lt;PublishNode&gt;()
    ///         .Otherwise().Then&lt;ArchiveNode&gt;())
    ///     .Build();
    ///
    /// // App code answers the wait.
    /// await agentClient.SignalAsync(runId, new EditorReview(Approved: true, Notes: null), dedupeKey: reviewId, sender: editorId);
    /// </code>
    /// </example>
    public TChain WaitFor<TSignal>(
        TimeSpan? timeout, [AgentRoute] Func<TState, TSignal, TState> onSignal, Action<AgentTimeoutPath<TState>>? onTimeout = null, string? name = null)
        where TSignal : class, IAgentSignal
    {
        ArgumentNullException.ThrowIfNull(onSignal);
        AgentTimeoutPath<TState>? path = null;
        if (onTimeout is not null)
        {
            path = new AgentTimeoutPath<TState>();
            onTimeout(path);
        }
        var construct = name is null ? $"WaitFor<{typeof(TSignal).Name}>()" : $"WaitFor<{typeof(TSignal).Name}>(\"{name}\")";
        Add(new WaitConstruct<TState, TSignal>(name ?? PositionIds.Of(typeof(TSignal)), construct, timeout, onSignal, path));
        return (TChain)this;
    }

    /// <summary>
    /// Adds a position that proposes the governed effect <paramref name="effect"/> builds from the state, folds the
    /// effect's outcome into the state with <paramref name="onOutcome"/>, and goes on with the rest of the chain.
    /// The graph never does the effect. A governed step checks the controls, the agent's capabilities, and the
    /// policies, records the decision, waits for an approval when a policy asks for one, and dispatches the effect
    /// through its handler when it is allowed. The outcome is one of three: succeeded, with the handler's result;
    /// denied; or unknown, when an attempt may have dispatched the effect and its result was lost.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The position's id is <paramref name="name"/>, or else the effect type's name in kebab case without one
    /// <c>Node</c> or <c>Step</c> suffix: a proposal of <c>IssueRefund</c> is at <c>issue-refund</c>. Inside a
    /// fragment, the graph puts the fragment's prefix and a <c>/</c> before the id, and the whole id is at most 64
    /// characters. A run that waits for the decision stores the id, so treat it like an agent name. A graph that
    /// proposes one effect type twice needs a name at one of the proposals. The proposal is a position of its own, so
    /// the run's history names it twice: once when it proposes the effect, and once when it folds the outcome. Neither
    /// run is a step.
    /// </para>
    /// <para>
    /// Register the effect, its handler, and its policies with <c>UseGovernance(g =&gt; g.Effect&lt;TEffect, TResult, THandler&gt;())</c>,
    /// declare the capabilities it requires with <see cref="AgentGraph{TState}.Requires"/>, and list
    /// <typeparamref name="TEffect"/> and <typeparamref name="TResult"/> in the agent's <c>JsonSerializerContext</c>.
    /// </para>
    /// <para>
    /// Both functions must be pure: each reads only what it is given. <paramref name="effect"/> runs over a fresh
    /// copy of the state the run committed, and <paramref name="onOutcome"/> over a fresh copy of the state the run
    /// committed with the proposal. A function that throws fails the run at once, and so does a fold that returns
    /// null, because a retry over the same values gets the same answer.
    /// Under <c>BackWaveHarness</c>, each function runs twice, each time over fresh copies of the state and the
    /// outcome, and two different answers fail the run.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEffect">An <see cref="EffectAttribute"/> record whose dispatch returns <typeparamref name="TResult"/>.</typeparam>
    /// <typeparam name="TResult">What the effect's handler returns, which <paramref name="onOutcome"/> reads when the effect succeeds.</typeparam>
    /// <param name="effect">
    /// Builds the effect from the state: a pure function of the state.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="onOutcome">
    /// Folds the outcome into the state: a pure function of the two that returns the new state.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="name">The position's id, or null for the id the effect type gives.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="effect"/> or <paramref name="onOutcome"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;SupportState&gt;.Create("customer-support")
    ///     .Requires("payments.refund")
    ///     .Then&lt;DetermineResolutionNode&gt;()
    ///     .Propose&lt;IssueRefund, RefundReceipt&gt;(                 // position "issue-refund"
    ///         s =&gt; new IssueRefund(s.OrderId, s.RefundAmount),
    ///         onOutcome: (s, outcome) =&gt; outcome switch
    ///         {
    ///             EffectOutcome&lt;RefundReceipt&gt;.Succeeded paid =&gt; s with { RefundId = paid.Result.RefundId },
    ///             EffectOutcome&lt;RefundReceipt&gt;.Denied denied =&gt; s with { Note = $"refund denied: {denied.Reason}" },
    ///             _ =&gt; s with { Note = "refund state unknown, check the payment system" },
    ///         })
    ///     .Then&lt;FinalizeNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Propose<TEffect, TResult>(
        [AgentRoute] Func<TState, TEffect> effect, [AgentRoute] Func<TState, EffectOutcome<TResult>, TState> onOutcome, string? name = null)
        where TEffect : class, IEffect<TResult>, IEffectContract
    {
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(onOutcome);
        var types = $"{typeof(TEffect).Name}, {typeof(TResult).Name}";
        var construct = name is null ? $"Propose<{types}>()" : $"Propose<{types}>(\"{name}\")";
        Add(new ProposeConstruct<TState, TEffect, TResult>(name ?? PositionIds.Of(typeof(TEffect)), construct, effect, onOutcome));
        return (TChain)this;
    }

    /// <summary>
    /// Adds a position that starts a child run of <typeparamref name="TAgent"/> with the state
    /// <paramref name="start"/> builds, waits for the child to end, folds how it ended into the state with
    /// <paramref name="onEnd"/>, and goes on with the rest of the chain. The child is a run of its own, with its own
    /// id, history, and state type. A child that fails or is cancelled never fails this run: <paramref name="onEnd"/>
    /// reads how it ended, and the graph decides.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The position's id is <paramref name="name"/>, or else the agent type's name in kebab case without one
    /// <c>Node</c> or <c>Step</c> suffix: a child of <c>RefundAgent</c> is at <c>refund-agent</c>. Inside a
    /// fragment, the graph puts the fragment's prefix and a <c>/</c> before the id, and the whole id is at most 64
    /// characters. A run that waits for its child stores the id, so treat it like an agent name. The child start is a
    /// position of its own, so the run's history names it twice: once when it starts the child, and once when it folds
    /// how the child ended. Neither run is a step.
    /// </para>
    /// <para>
    /// Add <typeparamref name="TAgent"/> in the same <c>UseAgents</c> call: it refuses a graph whose child agent it
    /// does not add. The child inherits this run's principal, subject, and scope attributes, and draws on this
    /// run's budgets as well as its own. It may use a capability only when its own agent and every run above it
    /// declare it. A cancel of this run reaches the child too.
    /// </para>
    /// <para>
    /// Both functions must be pure: each reads only what it is given. <paramref name="start"/> runs over a fresh
    /// copy of the state the run committed, and <paramref name="onEnd"/> over a fresh copy of the state the run
    /// committed with the child start. A function that throws fails the run at once, and so does a start or a
    /// fold that returns null, because a retry over the same values gets the same answer.
    /// Under <c>BackWaveHarness</c>, each function runs twice, each time over fresh copies of the state and the
    /// child's end, and two different answers fail the run.
    /// </para>
    /// </remarks>
    /// <typeparam name="TAgent">A registered agent class, either an <see cref="AgentAttribute"/> class or a graph agent.</typeparam>
    /// <typeparam name="TChildState">The child agent's state type.</typeparam>
    /// <param name="start">
    /// Builds the child's initial state from this run's state: a pure function of the state.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="onEnd">
    /// Folds how the child ended into the state: completed with its final state, failed, or cancelled. A pure
    /// function of the two that returns the new state.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="name">The position's id, or null for the id the agent type gives.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="start"/> or <paramref name="onEnd"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;SupportState&gt;.Create("refund-desk")
    ///     .Requires("payments.refund")
    ///     .Then&lt;AnalyzeTicketNode&gt;()
    ///     .Child&lt;RefundAgent, RefundState&gt;(                     // position "refund-agent"
    ///         start: s =&gt; new RefundState(s.OrderId, s.RefundAmount),
    ///         onEnd: (s, child) =&gt; child is ChildOutcome&lt;RefundState&gt;.Completed done
    ///             ? s with { Resolution = done.State.Outcome }
    ///             : s with { Resolution = "the refund run did not complete" })
    ///     .Then&lt;FinalizeNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Child<TAgent, TChildState>(
        [AgentRoute] Func<TState, TChildState> start, [AgentRoute] Func<TState, ChildOutcome<TChildState>, TState> onEnd, string? name = null)
        where TAgent : IAgent<TChildState>
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(onEnd);
        var types = $"{typeof(TAgent).Name}, {typeof(TChildState).Name}";
        var construct = name is null ? $"Child<{types}>()" : $"Child<{types}>(\"{name}\")";
        Add(new ChildConstruct<TState, TAgent, TChildState>(name ?? PositionIds.Of(typeof(TAgent)), construct, start, onEnd));
        return (TChain)this;
    }
}
