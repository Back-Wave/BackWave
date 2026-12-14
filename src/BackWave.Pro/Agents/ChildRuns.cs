using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>How a child run ended, as the node after it reads it: the kind, why, and the final state's bytes and serializer.</summary>
internal sealed record ChildEnd(Guid RunId, ChildEndKind Kind, string Reason, ReadOnlyMemory<byte> State, JsonSerializerOptions? Json);

/// <summary>How a child run ended.</summary>
internal enum ChildEndKind
{
    Completed,
    Failed,
    Cancelled,
}
