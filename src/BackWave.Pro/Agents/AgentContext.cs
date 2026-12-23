using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>The context a node runs in: which run, which node execution, and which attempt.</summary>
/// <param name="runId">The run the node belongs to.</param>
/// <param name="executionId">The node execution: the same across every attempt of this node.</param>
/// <param name="attempt">The attempt number, starting at 1.</param>
/// <param name="node">The name of the running node.</param>
/// <param name="cancellationToken">Signaled when the attempt should stop.</param>
public sealed class AgentContext(Guid runId, Guid executionId, int attempt, string node, CancellationToken cancellationToken)
{
    /// <summary>The run the node belongs to.</summary>
    public Guid RunId { get; } = runId;

    /// <summary>The node execution: the same across every attempt of this node.</summary>
    public Guid ExecutionId { get; } = executionId;

    /// <summary>The attempt number, starting at 1.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>The name of the running node.</summary>
    public string Node { get; } = node;

    /// <summary>Signaled when the attempt should stop.</summary>
    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>
    /// The capabilities the controls took away from this run when the node started, sorted. <c>*</c> stands
    /// for every capability.
    /// </summary>
    public IReadOnlyList<string> Revoked { get; internal init; } = [];

    internal object? JoinedBranches { get; set; }

    internal AgentWake? Wake { get; set; }

    internal JsonSerializerOptions? Json { get; set; }

    internal EffectResult? Effected { get; set; }

    internal ChildEnd? ChildEnded { get; set; }

    internal bool RunsRoutesTwice { get; init; }

    internal AgentCatalog? Catalog { get; set; }

    internal JsonSerializerOptions? Strict { get; set; }

    /// <summary>The loop passes the route to this node committed.</summary>
    internal RouteCursor Cursor { get; init; }

    /// <summary>The fan-out branch this node runs as, or null when it runs outside a fan-out.</summary>
    internal string? Branch { get; init; }

    /// <summary>
    /// True when the node runs again after a <see cref="NodeResult{TState}.Suspend"/> whose timeout passed
    /// before its signal came.
    /// </summary>
    public bool TimedOut => Wake is AgentWake.TimedOut;

    /// <summary>The signal this node waited for, when it runs again after a <see cref="NodeResult{TState}.Suspend"/>.</summary>
    /// <typeparam name="TSignal">The signal record the node suspended for.</typeparam>
    /// <returns>The signal, or null when the node did not wake with a <typeparamref name="TSignal"/>.</returns>
    /// <exception cref="InvalidOperationException">The agent's <c>JsonSerializerContext</c> does not list <typeparamref name="TSignal"/>.</exception>
    public TSignal? Signal<TSignal>()
        where TSignal : class, IAgentSignal
        => Wake is AgentWake.Signal signal && signal.WaitKey == TSignal.SignalName
            ? JsonSerializer.Deserialize(signal.Payload.Span, AgentJson.SignalTypeInfo<TSignal>(Json!))
            : null;

    /// <summary>
    /// How the governed effect proposed before this node ended, when the node runs as the <c>then</c> of a
    /// <see cref="NodeResult{TState}.Effect"/>: succeeded with the dispatch's result, denied, or unknown.
    /// </summary>
    /// <typeparam name="TResult">What the effect's dispatch returns.</typeparam>
    /// <returns>The outcome, or null when this node does not run after an effect.</returns>
    /// <exception cref="InvalidOperationException">The agent's <c>JsonSerializerContext</c> does not list <typeparamref name="TResult"/>.</exception>
    public EffectOutcome<TResult>? Outcome<TResult>() => Effected switch
    {
        null => null,
        { Verdict: EffectVerdict.Succeeded } succeeded => new EffectOutcome<TResult>.Succeeded(JsonSerializer.Deserialize(
            succeeded.Result.Span,
            StrictJson.TypeInfo<TResult>(Json!) ?? throw new InvalidOperationException(
                $"Effect result {typeof(TResult).Name} is not in the agent's JsonSerializerContext. Add [JsonSerializable(typeof({typeof(TResult).Name}))] to it."))!),
        { Verdict: EffectVerdict.Denied } denied => new EffectOutcome<TResult>.Denied(denied.Reason!),
        { } unknown => new EffectOutcome<TResult>.Unknown(unknown.Reason!),
    };

    /// <summary>
    /// How the child run started before this node ended, when the node runs as the <c>then</c> of a
    /// <see cref="NodeResult{TState}.StartChild"/>: completed with its final state, failed, or cancelled.
    /// </summary>
    /// <typeparam name="TChildState">The child agent's state type.</typeparam>
    /// <returns>The outcome, or null when this node does not run after a child run.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TChildState"/> is not the child agent's state type.</exception>
    public ChildOutcome<TChildState>? Child<TChildState>() => ChildEnded switch
    {
        null => null,
        { StateType: { } type } when type != typeof(TChildState).FullName => throw new InvalidOperationException(
            $"Agent node '{Node}' read its child run as {typeof(TChildState).FullName}, but the child agent keeps its state as {type}."),
        { Kind: ChildEndKind.Completed } completed => new ChildOutcome<TChildState>.Completed(
            completed.RunId,
            JsonSerializer.Deserialize(
                completed.State.Span,
                completed.Json?.TypeInfoResolver?.GetTypeInfo(typeof(TChildState), completed.Json) as JsonTypeInfo<TChildState> ?? throw new InvalidOperationException(
                    $"Agent node '{Node}' read its child run as {typeof(TChildState).Name}, which is not the child agent's state type."))!),
        { Kind: ChildEndKind.Failed } failed => new ChildOutcome<TChildState>.Failed(failed.RunId, failed.Reason),
        { } cancelled => new ChildOutcome<TChildState>.Cancelled(cancelled.RunId, cancelled.Reason),
    };

    /// <summary>The outcome of every branch of the fan-out this node joins, by branch name.</summary>
    /// <typeparam name="TState">The agent's state type.</typeparam>
    /// <returns>The outcomes, or null when this node is not running as the join of a fan-out.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TState"/> is not the agent's state type.</exception>
    public IReadOnlyDictionary<string, BranchOutcome<TState>>? Branches<TState>() => JoinedBranches switch
    {
        null => null,
        IReadOnlyDictionary<string, BranchOutcome<TState>> outcomes => outcomes,
        _ => throw new InvalidOperationException($"Agent node '{Node}' read its branches as {typeof(TState).Name}, which is not its agent's state type."),
    };
}
