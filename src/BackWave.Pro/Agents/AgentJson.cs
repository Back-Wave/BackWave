using System.Text.Json.Serialization;

namespace BackWave.Pro.Agents;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentSeed))]
[JsonSerializable(typeof(AgentSlot))]
[JsonSerializable(typeof(SlotOutput))]
internal sealed partial class AgentJson : JsonSerializerContext;
