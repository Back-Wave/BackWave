using System.Buffers;
using System.Text;
using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>
/// The immutable facts of a run, written once at start and copied forward raw into every slot's payload,
/// so a field an older definition version wrote survives. It never holds a grant or a credential.
/// </summary>
/// <param name="RunId">The run, equal to the first segment's workflow id.</param>
/// <param name="Definition">The agent definition's stable name.</param>
/// <param name="Version">The definition version the run started on.</param>
/// <param name="Deployment">The deployment the run started in.</param>
/// <param name="Agent">The agent identity the run acts as.</param>
/// <param name="Principal">Who started the run, or null.</param>
/// <param name="Subject">What the run is about, or null.</param>
/// <param name="Attributes">The run's scope attributes.</param>
/// <param name="StartEpoch">The run's control epoch at start.</param>
/// <param name="StartedAt">When the run started.</param>
/// <param name="RunKey">The 32-byte key of the run's state addresses.</param>
/// <param name="Input">The address of the run's initial state.</param>
internal sealed record AgentSeed(
    Guid RunId,
    string Definition,
    int Version,
    string Deployment,
    string Agent,
    string? Principal,
    string? Subject,
    IReadOnlyDictionary<string, string> Attributes,
    long StartEpoch,
    DateTimeOffset StartedAt,
    byte[] RunKey,
    StateAddress Input);

/// <summary>
/// The payload of an <c>agent-slot</c> job: only the parent slot's id, and the raw seed under the reserved
/// Workflow Input key.
/// </summary>
/// <param name="Parent">The slot whose committed output this slot continues from, or null for the root slot.</param>
internal sealed record AgentSlot(Guid? Parent)
{
    public const string WireName = "agent-slot";

    private const string SeedKey = "$backwave.workflowInput";

    private static readonly byte[] SeedKeyUtf8 = Encoding.UTF8.GetBytes(SeedKey);

    /// <summary>A slot payload holding <paramref name="parent"/> and the raw <paramref name="seed"/> JSON verbatim.</summary>
    public static byte[] Payload(Guid? parent, ReadOnlySpan<byte> seed)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("parent");
            if (parent is { } id)
            {
                writer.WriteStringValue(id);
            }
            else
            {
                writer.WriteNullValue();
            }
            writer.WritePropertyName(SeedKeyUtf8);
            writer.WriteRawValue(seed, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The raw seed JSON a slot payload carries.</summary>
    public static byte[] RawSeed(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty(SeedKeyUtf8, out var seed)
            || seed.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("An agent-slot payload carries no run seed.");
        }
        return Encoding.UTF8.GetBytes(seed.GetRawText());
    }
}
