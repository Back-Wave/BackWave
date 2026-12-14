using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackWave.Pro.Agents;

/// <summary>
/// Registers the governed effects of this host and the policies that authorize them, in
/// <c>AgentsBuilder.UseGovernance</c>. Every host of one deployment registers the same effects and policies,
/// so each decides a proposal the same way. A governed step checks, in this order: the controls, the agent's
/// declared capabilities, the policies of the effect, the constraints of every effect, and the external
/// engine. The first deny decides. An effect is allowed only when nothing denies and at least one policy of
/// the effect or the external engine covers it; a constraint never covers an effect alone. A policy that
/// throws, and an external engine that throws, times out, or is not registered, deny.
/// </summary>
/// <example>
/// <code>
/// agents.UseGovernance(g =&gt; g
///     .Effect&lt;IssueRefund, RefundReceipt, RefundHandler&gt;()
///     .Policy&lt;IssueRefund&gt;("refund-limit", r =&gt; r.Effect.Amount &lt;= 100m ? PolicyDecision.Allow : PolicyDecision.Deny("over 100"))
///     .Constraint("business-hours", r =&gt; r.Now.Hour is &gt;= 8 and &lt; 18 ? PolicyDecision.Allow : PolicyDecision.Deny("after hours")));
/// </code>
/// </example>
public sealed class GovernanceBuilder
{
    private static readonly TimeSpan MaxEngineTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxApprovalTimeout = TimeSpan.FromDays(365);

    private readonly IServiceCollection _services;
    private readonly Dictionary<string, EffectRegistration> _effects = new(StringComparer.Ordinal);
    private readonly List<(string Effect, string Name, Func<EffectRequest, object, PolicyDecision> Check)> _policies = [];
    private readonly List<NamedConstraint> _constraints = [];
    private ExternalEngine? _engine;
    private TimeSpan _approvalTimeout = DefaultApprovalTimeout;
    private Func<AgentApproverRequest, CancellationToken, ValueTask<bool>>? _checkApprover;

    internal GovernanceBuilder(IServiceCollection services) => _services = services;

    /// <summary>
    /// Registers a governed effect and its handler. The handler resolves from DI once per attempt, with its
    /// constructor dependencies.
    /// </summary>
    /// <typeparam name="TEffect">An <see cref="EffectAttribute"/> record.</typeparam>
    /// <typeparam name="TResult">What its dispatch returns.</typeparam>
    /// <typeparam name="THandler">The handler that dispatches it.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">Another registered effect has the same name.</exception>
    public GovernanceBuilder Effect<TEffect, TResult, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where TEffect : class, IEffect<TResult>, IEffectContract
        where THandler : class, IEffectHandler<TEffect, TResult>
    {
        if (!_effects.TryAdd(TEffect.EffectName, new EffectRegistration<TEffect, TResult>(services => services.GetRequiredService<THandler>())))
        {
            throw new InvalidOperationException(
                $"Two effects are named '{TEffect.EffectName}'. An effect name must be unique in a host; {typeof(TEffect).Name} repeats it.");
        }
        _services.TryAddScoped<THandler>();
        return this;
    }

    /// <summary>
    /// Adds a policy of one effect. It must be pure: it reads only the request, and it never does I/O. One
    /// allowing policy of an effect, with nothing denying, allows the effect.
    /// </summary>
    /// <typeparam name="TEffect">The effect it decides, registered with <see cref="Effect{TEffect, TResult, THandler}"/>.</typeparam>
    /// <param name="name">The policy's name, as decision records show it.</param>
    /// <param name="policy">Decides one request.</param>
    /// <returns>This builder.</returns>
    public GovernanceBuilder Policy<TEffect>(string name, Func<EffectRequest<TEffect>, PolicyDecision> policy)
        where TEffect : class, IEffectContract
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(policy);
        _policies.Add((TEffect.EffectName, name, (request, effect) => policy(new EffectRequest<TEffect>(request, (TEffect)effect))));
        return this;
    }

    /// <summary>
    /// Adds a constraint that every effect must pass. It must be pure. It can deny an effect, but it never
    /// allows one alone: an effect needs a policy of its own or the external engine.
    /// </summary>
    /// <param name="name">The constraint's name, as decision records show it.</param>
    /// <param name="constraint">Decides one request. The request is an <see cref="EffectRequest{TEffect}"/> of the proposed effect.</param>
    /// <returns>This builder.</returns>
    public GovernanceBuilder Constraint(string name, Func<EffectRequest, PolicyDecision> constraint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(constraint);
        _constraints.Add(new NamedConstraint(name, constraint));
        return this;
    }

    /// <summary>
    /// Asks an external policy engine about every effect, after the policies and the constraints. It covers an
    /// effect the way a policy of the effect does. It resolves from DI as a singleton. When it throws, takes
    /// longer than <paramref name="timeout"/>, or is not registered, the effect is denied.
    /// </summary>
    /// <typeparam name="TEngine">The engine.</typeparam>
    /// <param name="timeout">How long one evaluation may take, more than zero and at most five minutes.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">An external engine is already set.</exception>
    public GovernanceBuilder ExternalEngine<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TEngine>(TimeSpan timeout)
        where TEngine : class, IExternalPolicyEngine
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, MaxEngineTimeout);
        if (_engine is not null)
        {
            throw new InvalidOperationException("An external policy engine is already set. A host asks at most one.");
        }
        _services.TryAddSingleton<TEngine>();
        _engine = new ExternalEngine(services => services.GetService<TEngine>(), timeout);
        return this;
    }

    /// <summary>
    /// How long a run waits for an approval that <see cref="PolicyDecision.RequireApproval"/> asked for, from when
    /// the governed step asked. When no approval comes by then, the effect is denied, and the decision is
    /// recorded. Defaults to 7 days; at most 365 days. An approval sent while a disable or a quarantine holds the
    /// run waits in its inbox for <see cref="AgentsBuilder.SignalRetention"/>.
    /// </summary>
    /// <param name="timeout">More than zero and at most 365 days.</param>
    /// <returns>This builder.</returns>
    public GovernanceBuilder ApprovalTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, MaxApprovalTimeout);
        _approvalTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Checks each approver when <see cref="IAgentClient.ApproveAsync"/> or <see cref="IAgentClient.RejectAsync"/>
    /// is called, before the answer reaches the run, for example that the approver did not start the run or may
    /// approve these parameters. False turns the approver away, and the run goes on waiting. With no check set,
    /// <see cref="AgentsBuilder.CheckSignal"/> checks the approver instead, as the sender of the approval's
    /// signal. With neither set, every approver is accepted, and the decision that uses the approval records
    /// that no check vetted the approver. The policies still run again after an approval, with
    /// <see cref="EffectRequest.Approver"/> set.
    /// </summary>
    /// <param name="check">True when the approver may answer the request.</param>
    /// <returns>This builder.</returns>
    public GovernanceBuilder CheckApprover(Func<AgentApproverRequest, CancellationToken, ValueTask<bool>> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        _checkApprover = check;
        return this;
    }

    internal AgentGovernanceSettings Build()
    {
        foreach (var (effect, name, check) in _policies)
        {
            if (!_effects.TryGetValue(effect, out var registration))
            {
                throw new InvalidOperationException(
                    $"Policy '{name}' decides effect '{effect}', which is not registered. Register it with Effect<TEffect, TResult, THandler>().");
            }
            registration.AddPolicy(name, check);
        }
        foreach (var registration in _effects.Values)
        {
            foreach (var capability in registration.Requires)
            {
                if (!ScopeAttributes.IsValue(capability))
                {
                    throw new InvalidOperationException(
                        $"Effect '{registration.Name}' requires capability '{capability}', which cannot index a run. A capability is 1 to " +
                        $"{ScopeAttributes.MaxValueLength} visible ASCII characters, with no space.");
                }
            }
        }
        return new AgentGovernanceSettings(_effects, _constraints, _engine, _approvalTimeout, _checkApprover);
    }
}

/// <summary>
/// One proposed effect, as a policy, a constraint, and the external engine see it: the run's facts, the
/// effect, and its parameters.
/// </summary>
public record EffectRequest
{
    /// <summary>The run.</summary>
    public Guid RunId { get; init; }

    /// <summary>The governed step that decides.</summary>
    public Guid ExecutionId { get; init; }

    /// <summary>The action: the node execution that proposed the effect, and the effect's idempotency key.</summary>
    public Guid ActionId { get; init; }

    /// <summary>The governed step's attempt, starting at 1.</summary>
    public int Attempt { get; init; }

    /// <summary>The agent definition's name.</summary>
    public string Definition { get; init; } = "";

    /// <summary>The definition version the run started on.</summary>
    public int DefinitionVersion { get; init; }

    /// <summary>The deployment the run started in.</summary>
    public string Deployment { get; init; } = "";

    /// <summary>The agent identity the run acts as.</summary>
    public string Agent { get; init; } = "";

    /// <summary>Who started the run, or null.</summary>
    public string? Principal { get; init; }

    /// <summary>What the run is about, or null.</summary>
    public string? Subject { get; init; }

    /// <summary>The run's scope attributes.</summary>
    public ScopeAttributes Attributes { get; init; } = ScopeAttributes.Empty;

    /// <summary>The effect's name.</summary>
    public string EffectName { get; init; } = "";

    /// <summary>The capabilities the effect requires.</summary>
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];

    /// <summary>The effect's members as the governed step parsed them, in camel case, without its ignored members.</summary>
    public JsonElement Parameters { get; init; }

    /// <summary>When the governed step decides.</summary>
    public DateTimeOffset Now { get; init; }

    /// <summary>
    /// Who approved the effect, when the step decides after an approval of it came; null otherwise. A policy that
    /// required the approval returns <see cref="PolicyDecision.Allow"/> when this approver meets it, or
    /// <see cref="PolicyDecision.RequireApproval"/> again to turn the approver's answer away, so the run waits for
    /// another answer until the same deadline; for example a refund over 10,000 that needs a manager.
    /// </summary>
    public string? Approver { get; init; }
}

/// <summary>One proposed <typeparamref name="TEffect"/>, parsed.</summary>
/// <typeparam name="TEffect">The effect record.</typeparam>
public sealed record EffectRequest<TEffect> : EffectRequest
{
    /// <summary>Creates a request of <paramref name="effect"/> with the facts of <paramref name="request"/>.</summary>
    /// <param name="request">The run's facts.</param>
    /// <param name="effect">The effect.</param>
    [SetsRequiredMembers]
    public EffectRequest(EffectRequest request, TEffect effect)
        : base(request)
        => Effect = effect;

    /// <summary>The effect, parsed from the proposal.</summary>
    public required TEffect Effect { get; init; }
}

/// <summary>
/// What a policy, a constraint, or the external engine decides about one effect: allow it, deny it for a reason,
/// or allow it only once a person approves it.
/// </summary>
public sealed record PolicyDecision
{
    private PolicyDecision(bool isAllowed, bool requiresApproval, string? reason)
    {
        IsAllowed = isAllowed;
        RequiresApproval = requiresApproval;
        Reason = reason;
    }

    /// <summary>Allow the effect, unless another check denies it.</summary>
    public static PolicyDecision Allow { get; } = new(true, false, null);

    /// <summary>True when the decision allows the effect.</summary>
    public bool IsAllowed { get; }

    /// <summary>True when the decision allows the effect only once a person approves it.</summary>
    public bool RequiresApproval { get; }

    /// <summary>Why the effect is denied or needs an approval; null when it is allowed.</summary>
    public string? Reason { get; }

    /// <summary>Deny the effect.</summary>
    /// <param name="reason">Why, as the decision record and the node after the effect show it.</param>
    /// <returns>The decision.</returns>
    public static PolicyDecision Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, false, reason);
    }

    /// <summary>
    /// Allow the effect only once a person approves this exact action, unless another check denies it. The run
    /// waits for the approval up to <see cref="GovernanceBuilder.ApprovalTimeout"/>, and the policies run again
    /// when it comes, with <see cref="EffectRequest.Approver"/> set. A check that returns this again for that
    /// approver turns the answer away, and the run waits for another one; a check that returns
    /// <see cref="Allow"/> accepts it.
    /// </summary>
    /// <param name="reason">Why the effect needs an approval, as the decision record shows it.</param>
    /// <returns>The decision.</returns>
    public static PolicyDecision RequireApproval(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, true, reason);
    }
}

/// <summary>
/// A policy engine outside the app, such as an OPA server, that <see cref="GovernanceBuilder.ExternalEngine{TEngine}"/>
/// asks about every effect.
/// </summary>
public interface IExternalPolicyEngine
{
    /// <summary>Decides one effect.</summary>
    /// <param name="request">The effect and the run's facts. It is an <see cref="EffectRequest{TEffect}"/> of the proposed effect.</param>
    /// <param name="cancellationToken">Signaled at the engine's timeout, or when the attempt should stop.</param>
    /// <returns>The decision. A throw or a timeout denies.</returns>
    ValueTask<PolicyDecision> EvaluateAsync(EffectRequest request, CancellationToken cancellationToken);
}
