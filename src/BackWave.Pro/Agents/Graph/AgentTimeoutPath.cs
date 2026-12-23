namespace BackWave.Pro.Agents;

/// <summary>
/// The timeout path of a <see cref="AgentChain{TState, TChain}.WaitFor{TSignal}"/>: a chain that runs when the
/// wait's timeout passes before its signal comes. Every construct of a chain works in it. It goes on after the wait
/// when it ends, unless it ends the run with <see cref="Complete"/> or <see cref="Fail"/>.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
/// <example>
/// <code>
/// .WaitFor&lt;EditorReview&gt;(
///     timeout: TimeSpan.FromDays(2),
///     onSignal: (s, review) =&gt; s with { Approved = review.Approved },
///     onTimeout: late =&gt; late.Then&lt;EscalateNode&gt;())
/// </code>
/// </example>
public sealed class AgentTimeoutPath<TState> : AgentChain<TState, AgentTimeoutPath<TState>>
{
    internal AgentTimeoutPath() => End = new(Constructs);

    internal ChainEnd<TState> End { get; }

    /// <summary>
    /// Ends the run as completed when the path runs, with the state the last position committed. Nothing after the
    /// wait runs.
    /// </summary>
    public void Complete() => End.Complete();

    /// <summary>Ends the run as failed when the path runs. Nothing after the wait runs.</summary>
    /// <param name="reason">
    /// Gives the run's failure reason from the state. A pure function of the state: it reads only the state it is
    /// given, and returns the same reason for the same state.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="reason"/> is null.</exception>
    /// <example>
    /// <code>
    /// .WaitFor&lt;PaymentConfirmed&gt;(
    ///     timeout: TimeSpan.FromHours(1),
    ///     onSignal: (s, paid) =&gt; s with { PaidAt = paid.At },
    ///     onTimeout: late =&gt; late.Fail(s =&gt; $"order {s.OrderId} was not paid within an hour"))
    /// </code>
    /// </example>
    public void Fail(Func<TState, string> reason) => End.Fail(reason);

    private protected override void Add(GraphConstruct<TState> construct)
    {
        End.Adding();
        base.Add(construct);
    }
}
