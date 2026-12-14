using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>The governed effects of this host by name, the constraints of every effect, and the external engine.</summary>
internal sealed class AgentGovernanceSettings(
    IReadOnlyDictionary<string, EffectRegistration> effects, IReadOnlyList<NamedConstraint> constraints, ExternalEngine? engine)
{
    public static readonly AgentGovernanceSettings None = new(new Dictionary<string, EffectRegistration>(), [], null);

    public IReadOnlyList<NamedConstraint> Constraints { get; } = constraints;

    public ExternalEngine? Engine { get; } = engine;

    public EffectRegistration? Find(string effect) => effects.GetValueOrDefault(effect);
}

internal sealed record NamedConstraint(string Name, Func<EffectRequest, PolicyDecision> Check);

internal sealed record ExternalEngine(Func<IServiceProvider, IExternalPolicyEngine?> Resolve, TimeSpan Timeout);

/// <summary>A check bound to one request, run by the pure policy evaluation.</summary>
internal sealed record NamedCheck(string Name, Func<PolicyDecision> Decide);

/// <summary>What a strict parse of a proposal's parameters gave: the effect, or why it did not parse.</summary>
internal abstract record EffectParse
{
    private EffectParse()
    {
    }

    /// <summary>The parsed effect, its members as the contract serializes them, and its action hash.</summary>
    public sealed record Parsed(object Effect, JsonElement Parameters, string ActionHash) : EffectParse;

    /// <summary>The proposal does not parse into the effect, for <paramref name="Reason"/>.</summary>
    public sealed record Invalid(string Code, string Reason) : EffectParse;
}

/// <summary>One registered effect: its contract, its policies, and its handler, behind its type.</summary>
internal abstract class EffectRegistration
{
    public abstract string Name { get; }

    public abstract IReadOnlyList<string> Requires { get; }

    public abstract void AddPolicy(string name, Func<EffectRequest, object, PolicyDecision> check);

    /// <summary>Parses <paramref name="parameters"/> strictly into the effect with <paramref name="agent"/>'s serializer context.</summary>
    public abstract EffectParse Parse(JsonElement parameters, RegisteredAgent agent);

    /// <summary>The typed request of the parsed <paramref name="effect"/>.</summary>
    public abstract EffectRequest Typed(EffectRequest request, object effect);

    /// <summary>The effect's own policies, bound to <paramref name="request"/>.</summary>
    public abstract IReadOnlyList<NamedCheck> Policies(EffectRequest request, object effect);

    /// <summary>Dispatches the parsed <paramref name="effect"/> through its handler, and serializes the result with the agent's serializer.</summary>
    public abstract ValueTask<byte[]> DispatchAsync(
        IServiceProvider services, object effect, EffectContext context, RegisteredAgent agent, CancellationToken cancellationToken);
}

internal sealed class EffectRegistration<TEffect, TResult>(Func<IServiceProvider, IEffectHandler<TEffect, TResult>> handler) : EffectRegistration
    where TEffect : class, IEffect<TResult>, IEffectContract
{
    private readonly List<(string Name, Func<EffectRequest, object, PolicyDecision> Check)> _policies = [];

    public override string Name => TEffect.EffectName;

    public override IReadOnlyList<string> Requires { get; } = [.. TEffect.RequiredCapabilities];

    public override void AddPolicy(string name, Func<EffectRequest, object, PolicyDecision> check) => _policies.Add((name, check));

    public override EffectParse Parse(JsonElement parameters, RegisteredAgent agent)
    {
        if (StrictJson.TypeInfo<TEffect>(agent.StrictJson) is not { } effectInfo || StrictJson.TypeInfo<TResult>(agent.Json) is null)
        {
            return new EffectParse.Invalid(
                "effect-not-serializable",
                $"Agent '{agent.Definition.Name}' cannot serialize effect '{Name}': its JsonSerializerContext must list " +
                $"{typeof(TEffect).Name} and {typeof(TResult).Name}.");
        }
        if (StrictJson.Problem(parameters, effectInfo, agent.StrictJson) is { } problem)
        {
            return new EffectParse.Invalid("invalid-parameters", $"The parameters of effect '{Name}' do not parse: {problem}.");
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
        return new EffectParse.Parsed(effect, canonical, EffectRules.ActionHash(Name, canonical));
    }

    public override EffectRequest Typed(EffectRequest request, object effect) => new EffectRequest<TEffect>(request, (TEffect)effect);

    public override IReadOnlyList<NamedCheck> Policies(EffectRequest request, object effect)
        => [.. _policies.Select(policy => new NamedCheck(policy.Name, () => policy.Check(request, effect)))];

    public override async ValueTask<byte[]> DispatchAsync(
        IServiceProvider services, object effect, EffectContext context, RegisteredAgent agent, CancellationToken cancellationToken)
    {
        var result = await handler(services).DispatchAsync((TEffect)effect, context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToUtf8Bytes(result, StrictJson.TypeInfo<TResult>(agent.Json)!);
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
    /// The first member of an object that <paramref name="info"/> serializes and <paramref name="json"/> lacks,
    /// at any depth of nested objects, or that is not an object where one is expected; null when every member
    /// is present. A deserializer that ignores a missing member would fill it with its default instead.
    /// </summary>
    public static string? Problem(JsonElement json, JsonTypeInfo info, JsonSerializerOptions options, string path = "")
    {
        if (info.Kind != JsonTypeInfoKind.Object)
        {
            return null;
        }
        if (json.ValueKind != JsonValueKind.Object)
        {
            return $"{(path.Length == 0 ? "the parameters are" : $"member '{path}' is")} {json.ValueKind}, not an object";
        }
        foreach (var property in info.Properties)
        {
            if (property.Get is null)
            {
                continue;
            }
            var at = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
            if (!json.TryGetProperty(property.Name, out var value))
            {
                return $"member '{at}' is missing";
            }
            if (value.ValueKind == JsonValueKind.Object
                && options.TryGetTypeInfo(property.PropertyType, out var nested)
                && Problem(value, nested, options, at) is { } problem)
            {
                return problem;
            }
        }
        return null;
    }
}
