using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>The governed effects of this host by name, the constraints of every effect, and the external engine.</summary>
internal sealed class AgentGovernanceSettings(
    IReadOnlyDictionary<string, EffectRegistration> effects, IReadOnlyList<NamedConstraint> constraints, ExternalEngine? engine,
    TimeSpan approvalTimeout, Func<AgentApproverRequest, CancellationToken, ValueTask<bool>>? checkApprover,
    IReadOnlyList<ScopedBudget>? budgets = null)
{
    public static readonly AgentGovernanceSettings None = new(new Dictionary<string, EffectRegistration>(), [], null, TimeSpan.FromDays(7), null);

    /// <summary>The budgets this host sets above the run.</summary>
    public IReadOnlyList<ScopedBudget> Budgets { get; } = budgets ?? [];

    /// <summary>Every unit an effect of this host spends.</summary>
    public IEnumerable<string> Units => effects.Values.Select(e => e.Spend?.Unit).OfType<string>().Distinct(StringComparer.Ordinal);

    public IReadOnlyList<NamedConstraint> Constraints { get; } = constraints;

    public ExternalEngine? Engine { get; } = engine;

    /// <summary>How long a run waits for an approval, from the decision that asked for it.</summary>
    public TimeSpan ApprovalTimeout { get; } = approvalTimeout;

    /// <summary>The app's check of an approver at intake, or null to accept every approver.</summary>
    public Func<AgentApproverRequest, CancellationToken, ValueTask<bool>>? CheckApprover { get; } = checkApprover;

    public EffectRegistration? Find(string effect) => effects.GetValueOrDefault(effect);
}

internal sealed record NamedConstraint(string Name, Func<EffectRequest, PolicyDecision> Check);

internal sealed record ExternalEngine(Func<IServiceProvider, IExternalPolicyEngine?> Resolve, TimeSpan Timeout);

internal sealed record EffectPolicy(string Effect, string Name, Func<EffectRequest, object, PolicyDecision> Check, string? ScopedTo = null)
{
    public static EffectPolicy Of<TEffect>(string name, Func<EffectRequest<TEffect>, PolicyDecision> policy)
        where TEffect : class, IEffectContract
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(policy);
        return new(TEffect.EffectName, name, (request, effect) => policy(new EffectRequest<TEffect>(request, (TEffect)effect)));
    }

    public bool Decides(string definition) => ScopedTo is null || ScopedTo == definition;
}

/// <summary>A check bound to one request, run by the pure policy evaluation.</summary>
internal sealed record NamedCheck(string Name, Func<PolicyDecision> Decide);

/// <summary>What a strict parse of a proposal's parameters gave: the effect, or why it did not parse.</summary>
internal abstract record EffectParse
{
    private EffectParse()
    {
    }

    /// <summary>The parsed effect and its members as the contract serializes them.</summary>
    public sealed record Parsed(object Effect, JsonElement Parameters) : EffectParse;

    /// <summary>The proposal does not parse into the effect, for <paramref name="Reason"/>.</summary>
    public sealed record Invalid(string Code, string Reason) : EffectParse;
}

/// <summary>One registered effect: its contract, its policies, and its handler, behind its type.</summary>
internal abstract class EffectRegistration
{
    public abstract string Name { get; }

    public abstract IReadOnlyList<string> Requires { get; }

    /// <summary>What one dispatch may spend and what it did, or null when the effect spends from no budget.</summary>
    public EffectSpend? Spend { get; set; }

    public abstract void AddPolicy(EffectPolicy policy);

    /// <summary>Parses <paramref name="parameters"/> strictly into the effect with <paramref name="agent"/>'s serializer context.</summary>
    public abstract EffectParse Parse(JsonElement parameters, RegisteredAgent agent);

    /// <summary>The typed request of the parsed <paramref name="effect"/>.</summary>
    public abstract EffectRequest Typed(EffectRequest request, object effect);

    /// <summary>The effect's own policies that decide <paramref name="request"/>'s run, bound to it.</summary>
    public abstract IReadOnlyList<NamedCheck> Policies(EffectRequest request, object effect);

    /// <summary>Creates the effect's handler from <paramref name="services"/>. Nothing is dispatched yet.</summary>
    public abstract object CreateHandler(IServiceProvider services);

    /// <summary>
    /// Dispatches the parsed <paramref name="effect"/> through <paramref name="handler"/>, and serializes the result
    /// with the agent's serializer, with what the dispatch spent when the effect spends and reports it, or why that
    /// cannot be read.
    /// </summary>
    public abstract ValueTask<(byte[] Result, long? Actual, string? Unreadable)> DispatchAsync(
        object handler, object effect, EffectContext context, RegisteredAgent agent, CancellationToken cancellationToken);
}

internal sealed class EffectRegistration<TEffect, TResult>(Func<IServiceProvider, IEffectHandler<TEffect, TResult>> handler) : EffectRegistration
    where TEffect : class, IEffect<TResult>, IEffectContract
{
    private readonly List<EffectPolicy> _policies = [];

    public override string Name => TEffect.EffectName;

    public override IReadOnlyList<string> Requires { get; } = [.. TEffect.RequiredCapabilities];

    public override void AddPolicy(EffectPolicy policy) => _policies.Add(policy);

    public override EffectParse Parse(JsonElement parameters, RegisteredAgent agent)
    {
        if (StrictJson.TypeInfo<TEffect>(agent.StrictJson) is not { } effectInfo || StrictJson.TypeInfo<TResult>(agent.Json) is null)
        {
            return new EffectParse.Invalid(
                "effect-not-serializable",
                $"Agent '{agent.Definition.Name}' cannot serialize effect '{Name}': its JsonSerializerContext must list " +
                $"{typeof(TEffect).Name} and {typeof(TResult).Name}.");
        }
        TEffect? effect;
        try
        {
            effect = parameters.Deserialize(effectInfo);
        }
        catch (JsonException exception)
        {
            return new EffectParse.Invalid("invalid-parameters", $"The parameters of effect '{Name}' do not parse: {exception.Message}");
        }
        if (effect is null)
        {
            return new EffectParse.Invalid("invalid-parameters", $"The parameters of effect '{Name}' are null.");
        }
        var canonical = JsonSerializer.SerializeToElement(effect, effectInfo);
        if (StrictJson.Missing(parameters, canonical) is { } missing)
        {
            return new EffectParse.Invalid("invalid-parameters", $"The parameters of effect '{Name}' do not parse: member '{missing}' is missing.");
        }
        return new EffectParse.Parsed(effect, canonical);
    }

    public override EffectRequest Typed(EffectRequest request, object effect) => new EffectRequest<TEffect>(request, (TEffect)effect);

    public override IReadOnlyList<NamedCheck> Policies(EffectRequest request, object effect)
        => [.. _policies
            .Where(policy => policy.Decides(request.Definition))
            .Select(policy => new NamedCheck(policy.Name, () => policy.Check(request, effect)))];

    public override object CreateHandler(IServiceProvider services) => handler(services);

    public override async ValueTask<(byte[] Result, long? Actual, string? Unreadable)> DispatchAsync(
        object handler, object effect, EffectContext context, RegisteredAgent agent, CancellationToken cancellationToken)
    {
        var result = await ((IEffectHandler<TEffect, TResult>)handler).DispatchAsync((TEffect)effect, context, cancellationToken).ConfigureAwait(false);
        var (actual, unreadable) = Spend?.Read(result!) ?? (null, null);
        return (JsonSerializer.SerializeToUtf8Bytes(result, StrictJson.TypeInfo<TResult>(agent.Json)!), actual, unreadable);
    }
}

/// <summary>
/// The strict reading of a proposal's parameters: the agent's serializer context, with camel-case member names
/// compared by exact case, no member the contract does not have, and every member it serializes present.
/// </summary>
internal static class StrictJson
{
    /// <summary>The strict options over <paramref name="context"/>'s metadata.</summary>
    public static JsonSerializerOptions For(JsonSerializerContext context) => new()
    {
        TypeInfoResolver = context,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The serializer of <typeparamref name="T"/> in <paramref name="options"/>, or null when its context does not list it.</summary>
    public static JsonTypeInfo<T>? TypeInfo<T>(JsonSerializerOptions options)
        => options.TryGetTypeInfo(typeof(T), out var info) ? info as JsonTypeInfo<T> : null;

    /// <summary>
    /// The path of the first member that <paramref name="canonical"/>, the parsed effect as its contract
    /// serializes it, has and <paramref name="given"/> lacks, at any depth of objects, lists, and dictionaries;
    /// null when none is missing. A deserializer fills a missing member with its default, which the contract
    /// then writes, while a member the contract leaves out, such as a null under a conditional
    /// <see cref="JsonIgnoreAttribute"/>, may be missing.
    /// </summary>
    public static string? Missing(JsonElement given, JsonElement canonical, string path = "")
    {
        switch (canonical.ValueKind)
        {
            case JsonValueKind.Object when given.ValueKind == JsonValueKind.Object:
                foreach (var member in canonical.EnumerateObject())
                {
                    var at = path.Length == 0 ? member.Name : $"{path}.{member.Name}";
                    if (!given.TryGetProperty(member.Name, out var value))
                    {
                        return at;
                    }
                    if (Missing(value, member.Value, at) is { } missing)
                    {
                        return missing;
                    }
                }
                return null;
            case JsonValueKind.Array when given.ValueKind == JsonValueKind.Array:
                var index = 0;
                foreach (var (element, written) in given.EnumerateArray().Zip(canonical.EnumerateArray()))
                {
                    if (Missing(element, written, $"{path}[{index++}]") is { } missing)
                    {
                        return missing;
                    }
                }
                return null;
            default:
                return null;
        }
    }
}
