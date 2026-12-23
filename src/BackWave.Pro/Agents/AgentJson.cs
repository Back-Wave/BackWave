using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentSeed))]
[JsonSerializable(typeof(AgentSlot))]
[JsonSerializable(typeof(SlotOutput))]
[JsonSerializable(typeof(AgentControlSweep))]
[JsonSerializable(typeof(AgentChildWatch))]
[JsonSerializable(typeof(ChildReport))]
[JsonSerializable(typeof(ApprovalAnswer))]
[JsonSerializable(typeof(BoundExceededDetail))]
[JsonSerializable(typeof(ActualUnreadableDetail))]
[JsonSerializable(typeof(BudgetSetDetail))]
internal sealed partial class AgentJson : JsonSerializerContext
{
    /// <summary>The serializer of <typeparamref name="TSignal"/> in an agent's serializer options.</summary>
    /// <exception cref="InvalidOperationException">The options' context does not list <typeparamref name="TSignal"/>.</exception>
    public static JsonTypeInfo<TSignal> SignalTypeInfo<TSignal>(JsonSerializerOptions options)
        where TSignal : IAgentSignal
        => FindSignalTypeInfo<TSignal>(options) ?? throw new InvalidOperationException(
            $"Signal {typeof(TSignal).Name} is not in the agent's JsonSerializerContext. Add [JsonSerializable(typeof({typeof(TSignal).Name}))] to it.");

    /// <summary>The serializer of <typeparamref name="TSignal"/> in <paramref name="options"/>, or null when its context does not list it.</summary>
    public static JsonTypeInfo<TSignal>? FindSignalTypeInfo<TSignal>(JsonSerializerOptions options)
        => options.TypeInfoResolver?.GetTypeInfo(typeof(TSignal), options) as JsonTypeInfo<TSignal>;
}
