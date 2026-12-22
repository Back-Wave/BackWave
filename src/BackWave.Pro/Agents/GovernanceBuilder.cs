using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using BackWave.Storage;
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
    private readonly List<EffectPolicy> _policies = [];
    private readonly List<NamedConstraint> _constraints = [];
    private readonly List<(string Effect, EffectSpend Spend)> _spends = [];
    private readonly List<ScopedBudget> _budgets = [];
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
    /// allowing policy of an effect, with nothing denying, allows the effect. It decides for the runs of every
    /// agent; <see cref="AgentOptions.Policy{TEffect}"/> adds one that decides for the runs of one agent.
    /// </summary>
    /// <typeparam name="TEffect">The effect it decides, registered with <see cref="Effect{TEffect, TResult, THandler}"/>.</typeparam>
    /// <param name="name">The policy's name, as decision records show it.</param>
    /// <param name="policy">Decides one request.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty, or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is null.</exception>
    public GovernanceBuilder Policy<TEffect>(string name, Func<EffectRequest<TEffect>, PolicyDecision> policy)
        where TEffect : class, IEffectContract
    {
        _policies.Add(EffectPolicy.Of(name, policy));
        return this;
    }

    internal void AddScoped(string definition, IEnumerable<EffectPolicy> policies)
        => _policies.AddRange(policies.Select(policy => policy with { ScopedTo = definition }));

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
    /// Makes every dispatch of <typeparamref name="TEffect"/> spend <paramref name="unit"/>. Before the dispatch,
    /// the governed step reserves <paramref name="bound"/> on every budget of that unit the run draws on, in the
    /// transaction that records the Allow: the run's own budget (<see cref="AgentOptions.Budget"/>), the budgets
    /// <see cref="Budget"/> sets that match the run, and every ancestor run's budget. After it, the step charges
    /// what <paramref name="actual"/> reads from the result. A run whose Hard budget has too little left waits as
    /// <see cref="AgentWaitReason.BudgetExhausted"/> until <see cref="AgentOperator.SetBudgetAsync"/> raises it or the
    /// run is cancelled; a Hard budget denies an effect whose bound is null. A spending effect whose
    /// <paramref name="bound"/> throws or reads a negative value is denied before any policy or approval is asked,
    /// whether or not a budget limits the run. Spend is counted per run in
    /// <see cref="AgentRun.Totals"/> whether or not a budget limits it.
    /// </summary>
    /// <typeparam name="TEffect">The effect, registered with <see cref="Effect{TEffect, TResult, THandler}"/>.</typeparam>
    /// <typeparam name="TResult">What its dispatch returns.</typeparam>
    /// <param name="unit">What it spends, 1 to 64 visible ASCII characters without <c>/</c>, for example <c>usd-micros</c>.</param>
    /// <param name="bound">The most one dispatch can spend, 0 or more, or null when it is not known. It must be pure.</param>
    /// <param name="actual">
    /// What a dispatch spent, read from its result, or null when it does not say, which charges the bound. Without
    /// it every dispatch charges its bound. An actual above the bound is charged in full and recorded as a
    /// <see cref="GovernanceRecordKind.BudgetEvent"/> with reason code <c>bound-exceeded</c>.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="unit"/> is not valid.</exception>
    public GovernanceBuilder Spend<TEffect, TResult>(string unit, Func<TEffect, long?> bound, Func<TResult, long?>? actual = null)
        where TEffect : class, IEffect<TResult>, IEffectContract
    {
        RequireUnit(unit);
        ArgumentNullException.ThrowIfNull(bound);
        _spends.Add((TEffect.EffectName, new EffectSpend(
            unit, effect => bound((TEffect)effect), result => actual is null ? null : actual((TResult)result))));
        return this;
    }

    /// <summary>
    /// Checks each approver when <see cref="IAgentClient.ApproveAsync"/> or <see cref="IAgentClient.RejectAsync"/>
    /// is called, before the answer reaches the run, for example that the approver did not start the run or may
    /// approve these parameters. False turns the approver away, and the run goes on waiting. With no check set,
    /// <see cref="AgentsBuilder.CheckSignal"/> checks the approver instead, as the sender of the approval's
    /// signal. With neither set, every approver is accepted, and the decision that uses the approval records
    /// that no check vetted the approver. The policies still run again after an approval, with
    /// <see cref="EffectRequest.Approver"/> set, and one that returns <see cref="PolicyDecision.ApproverInsufficient"/>
    /// turns the approver away there.
    /// </summary>
    /// <param name="check">True when the approver may answer the request.</param>
    /// <returns>This builder.</returns>
    public GovernanceBuilder CheckApprover(Func<AgentApproverRequest, CancellationToken, ValueTask<bool>> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        _checkApprover = check;
        return this;
    }

    /// <summary>
    /// Sets a budget above the run: of one agent, of a scope attribute value, of each value of a scope attribute,
    /// or of everything. It is created with these terms when a run first spends from it, and it outlives every run.
    /// Later changes to its terms go through <see cref="AgentOperator.SetBudgetAsync"/>; changing them here
    /// changes only a budget not created yet.
    /// </summary>
    /// <param name="scope">Where it applies.</param>
    /// <param name="unit">What it counts, as an effect's <see cref="Spend{TEffect, TResult}"/> names it.</param>
    /// <param name="mode">Hard, which reserves each bound before the dispatch, or Soft, which overruns by the calls in flight.</param>
    /// <param name="limit">The most it may spend, 0 or more.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="unit"/> is not valid, or this scope already has a budget of the unit.</exception>
    public GovernanceBuilder Budget(AgentBudgetScope scope, string unit, BudgetMode mode, long limit)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.Key == ReservedKeys.Run)
        {
            throw new ArgumentException("A run's own budget is set with AgentOptions.Budget, or for one run with AgentOperator.SetBudgetAsync.", nameof(scope));
        }
        RequireUnit(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        if (_budgets.Any(b => b.Scope == scope && b.Unit == unit))
        {
            throw new ArgumentException($"Scope {scope.Key}={scope.Value ?? "*"} already has a budget of {unit}.", nameof(scope));
        }
        _budgets.Add(new ScopedBudget(scope, unit, mode, limit));
        return this;
    }

    internal AgentGovernanceSettings Build()
    {
        foreach (var (effect, spend) in _spends)
        {
            if (!_effects.TryGetValue(effect, out var spending))
            {
                throw new InvalidOperationException(
                    $"Effect '{effect}' spends {spend.Unit}, and it is not registered. Register it with Effect<TEffect, TResult, THandler>().");
            }
            if (spending.Spend is not null)
            {
                throw new InvalidOperationException($"Effect '{effect}' spends twice. An effect spends one unit.");
            }
            spending.Spend = spend;
        }
        foreach (var policy in _policies)
        {
            if (!_effects.TryGetValue(policy.Effect, out var registration))
            {
                throw new InvalidOperationException(
                    $"Policy '{policy.Name}' decides effect '{policy.Effect}', which is not registered. Register it with Effect<TEffect, TResult, THandler>().");
            }
            registration.AddPolicy(policy);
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
        return new AgentGovernanceSettings(_effects, _constraints, _engine, _approvalTimeout, _checkApprover, _budgets);
    }

    internal static void RequireUnit(string unit)
    {
        if (!BudgetRules.IsUnit(unit))
        {
            throw new ArgumentException($"The unit '{unit}' is not valid. A unit is 1 to 64 visible ASCII characters without '/'.", nameof(unit));
        }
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
    /// Who approved the effect, when the step decides after an approval of it came; null otherwise. The approval
    /// meets every check that returns <see cref="PolicyDecision.RequireApproval"/>, so a check that does not care
    /// who approves need not read this. A check that does returns
    /// <see cref="PolicyDecision.ApproverInsufficient"/> to turn this approver's answer away, so the run waits for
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
    private PolicyDecision(bool isAllowed, bool requiresApproval, bool isApproverInsufficient, string? reason)
    {
        IsAllowed = isAllowed;
        RequiresApproval = requiresApproval;
        IsApproverInsufficient = isApproverInsufficient;
        Reason = reason;
    }

    /// <summary>Allow the effect, unless another check denies it.</summary>
    public static PolicyDecision Allow { get; } = new(true, false, false, null);

    /// <summary>True when the decision allows the effect.</summary>
    public bool IsAllowed { get; }

    /// <summary>True when the decision allows the effect only once a person approves it.</summary>
    public bool RequiresApproval { get; }

    /// <summary>
    /// True when the decision turns the approver of the approval that came away, so the effect waits for
    /// another approver. <see cref="RequiresApproval"/> is true too.
    /// </summary>
    public bool IsApproverInsufficient { get; }

    /// <summary>Why the effect is denied or needs an approval; null when it is allowed.</summary>
    public string? Reason { get; }

    /// <summary>Deny the effect.</summary>
    /// <param name="reason">Why, as the decision record and the node after the effect show it.</param>
    /// <returns>The decision.</returns>
    public static PolicyDecision Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, false, false, reason);
    }

    /// <summary>
    /// Allow the effect only once a person approves this exact action, unless another check denies it. The run
    /// waits for the approval up to <see cref="GovernanceBuilder.ApprovalTimeout"/>, and the checks run again
    /// when it comes, with <see cref="EffectRequest.Approver"/> set. Any approver's approval meets this decision,
    /// so <c>r.Effect.Amount &gt; 100 ? RequireApproval("over 100") : Allow</c> is allowed by the first approval.
    /// To require a certain approver, return <see cref="ApproverInsufficient"/> for the others.
    /// </summary>
    /// <param name="reason">Why the effect needs an approval, as the decision record shows it.</param>
    /// <returns>The decision.</returns>
    public static PolicyDecision RequireApproval(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, true, false, reason);
    }

    /// <summary>
    /// Allow the effect only once a person approves it whom this check accepts. Before any approval came it asks
    /// for one, as <see cref="RequireApproval"/> does. After an approval came, it turns that approver's answer
    /// away: the decision records it, and the run waits for another answer until the same deadline. Return it
    /// when <see cref="EffectRequest.Approver"/> does not meet the check, for example a refund over 10,000 that
    /// a clerk approved and a manager must.
    /// </summary>
    /// <param name="reason">Why the approver does not meet the check, as the decision record shows it.</param>
    /// <returns>The decision.</returns>
    public static PolicyDecision ApproverInsufficient(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, true, true, reason);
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
