using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>
/// Marks a <c>partial</c> record as a governed effect: a protected action, such as a refund, that a node
/// never does itself. A node proposes it with the generated <c>Effect(state, effect, then: Next.&lt;Node&gt;)</c>.
/// A governed step then parses the proposal strictly, checks the controls, the agent's capabilities, and
/// the policies, records the decision, and dispatches the effect through its
/// <see cref="IEffectHandler{TEffect, TResult}"/>. The node <c>then</c> names reads the outcome with
/// <see cref="AgentContext.Outcome{TResult}"/>. The record implements <see cref="IEffect{TResult}"/>, and
/// the source generator adds <see cref="IEffectContract"/> to it. List the record and its result type in the
/// agent's <c>JsonSerializerContext</c>, and register the effect with
/// <c>UseGovernance(g =&gt; g.Effect&lt;TEffect, TResult, THandler&gt;())</c>.
/// </summary>
/// <param name="name">
/// The effect's stable name, 1 to 128 characters. Policies, audit records, and raw proposals name the effect
/// by it, so renaming the record never changes it.
/// </param>
/// <example>
/// <code>
/// [Effect("payments.refund", Requires = ["payments.refund"])]
/// public sealed partial record IssueRefund(string OrderId, decimal Amount) : IEffect&lt;RefundReceipt&gt;;
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EffectAttribute(string name) : Attribute
{
    /// <summary>The effect's stable name.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// The capabilities a run needs to dispatch the effect. An agent that does not declare every one of them in
    /// its <see cref="AgentAttribute.Requires"/> is denied, and a control that revokes one denies it too. Each
    /// is 1 to 128 visible ASCII characters, with no space.
    /// </summary>
    public string[] Requires { get; set; } = [];
}

/// <summary>A governed effect whose dispatch returns <typeparamref name="TResult"/>. Implement it on every <see cref="EffectAttribute"/> record.</summary>
/// <typeparam name="TResult">What the effect's handler returns, and what the node after it reads.</typeparam>
public interface IEffect<TResult>;

/// <summary>
/// An effect record whose name and required capabilities the source generator emitted. The generator adds
/// this interface to every <see cref="EffectAttribute"/> record; you never implement it by hand.
/// </summary>
public interface IEffectContract
{
    /// <summary>The effect's stable name.</summary>
    static abstract string EffectName { get; }

    /// <summary>The capabilities a run needs to dispatch the effect.</summary>
    static abstract IReadOnlyList<string> RequiredCapabilities { get; }
}

/// <summary>
/// Dispatches one governed effect: calls the system that does it. BackWave calls it only after the effect's
/// decision is recorded as allowed. It can call it more than once for one proposal, when an attempt ends
/// after the call and before its outcome is recorded, so pass <see cref="EffectContext.IdempotencyKey"/> to
/// the system, which then does the effect once. Register it with
/// <c>UseGovernance(g =&gt; g.Effect&lt;TEffect, TResult, THandler&gt;())</c>; it resolves from DI once per
/// attempt.
/// </summary>
/// <typeparam name="TEffect">The effect record.</typeparam>
/// <typeparam name="TResult">What the dispatch returns.</typeparam>
public interface IEffectHandler<in TEffect, TResult>
    where TEffect : IEffect<TResult>
{
    /// <summary>Does the effect.</summary>
    /// <param name="effect">The effect, parsed from the committed proposal.</param>
    /// <param name="context">The run, the action, and the idempotency key.</param>
    /// <param name="cancellationToken">Signaled when the attempt should stop.</param>
    /// <returns>
    /// The result the node after the effect reads. Throw when the effect may not have happened: nothing is
    /// recorded, the attempt is retried, and the retry dispatches again with the same key.
    /// </returns>
    ValueTask<TResult> DispatchAsync(TEffect effect, EffectContext context, CancellationToken cancellationToken);
}

/// <summary>What an <see cref="IEffectHandler{TEffect, TResult}"/> dispatches for.</summary>
/// <param name="runId">The run.</param>
/// <param name="executionId">The governed step that dispatches.</param>
/// <param name="actionId">The action: the node execution that proposed the effect.</param>
/// <param name="attempt">The governed step's attempt, starting at 1.</param>
public sealed class EffectContext(Guid runId, Guid executionId, Guid actionId, int attempt)
{
    /// <summary>The run.</summary>
    public Guid RunId { get; } = runId;

    /// <summary>The governed step that dispatches. A control that holds the run gives the step a new one.</summary>
    public Guid ExecutionId { get; } = executionId;

    /// <summary>The action: the node execution that proposed the effect, the same across every attempt and hold.</summary>
    public Guid ActionId { get; } = actionId;

    /// <summary>The governed step's attempt, starting at 1.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>
    /// The key the system that does the effect dedupes on: <see cref="ActionId"/> as text. Every dispatch of one
    /// proposal has the same key.
    /// </summary>
    public string IdempotencyKey => ActionId.ToString("D");
}

/// <summary>
/// A governed effect proposed by name with raw JSON parameters, for example as a model produced them. The
/// governed step parses the parameters strictly into the effect record: camel-case member names, exact case,
/// every member present, and no other member. A proposal that does not parse is denied and recorded.
/// </summary>
public sealed record Proposal
{
    /// <summary>The longest effect name, in characters.</summary>
    public const int MaxEffectNameLength = 128;

    /// <summary>Creates a proposal.</summary>
    /// <param name="effect">The effect's name, as its <see cref="EffectAttribute"/> gives it.</param>
    /// <param name="parameters">The effect's members, as a JSON object.</param>
    /// <exception cref="ArgumentException"><paramref name="effect"/> is empty or longer than <see cref="MaxEffectNameLength"/>.</exception>
    public Proposal(string effect, JsonElement parameters)
    {
        if (string.IsNullOrEmpty(effect) || effect.Length > MaxEffectNameLength)
        {
            throw new ArgumentException($"An effect name is 1 to {MaxEffectNameLength} characters; got '{effect}'.", nameof(effect));
        }
        Effect = effect;
        Parameters = parameters.Clone();
    }

    /// <summary>The effect's name.</summary>
    public string Effect { get; }

    /// <summary>The effect's members, as a JSON object.</summary>
    public JsonElement Parameters { get; }
}

/// <summary>How a governed effect ended, as the node after it reads it with <see cref="AgentContext.Outcome{TResult}"/>.</summary>
/// <typeparam name="TResult">What the effect's dispatch returns.</typeparam>
public abstract class EffectOutcome<TResult>
{
    private EffectOutcome()
    {
    }

    /// <summary>The effect was allowed and dispatched, and returned <see cref="Result"/>.</summary>
    public sealed class Succeeded : EffectOutcome<TResult>
    {
        internal Succeeded(TResult result) => Result = result;

        /// <summary>What the dispatch returned.</summary>
        public TResult Result { get; }
    }

    /// <summary>The effect was denied and never dispatched.</summary>
    public sealed class Denied : EffectOutcome<TResult>
    {
        internal Denied(string reason) => Reason = reason;

        /// <summary>Why it was denied.</summary>
        public string Reason { get; }
    }

    /// <summary>
    /// The effect may have happened: an earlier attempt dispatched it and ended before it recorded the outcome,
    /// and then it was denied, so it was not dispatched again.
    /// </summary>
    public sealed class Unknown : EffectOutcome<TResult>
    {
        internal Unknown(string reason) => Reason = reason;

        /// <summary>Why it is unknown, and why it was then denied.</summary>
        public string Reason { get; }
    }
}
