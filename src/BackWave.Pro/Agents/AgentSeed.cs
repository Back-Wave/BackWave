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
/// <param name="Capabilities">The capabilities the agent declared at the run's start. A seed written before they were recorded has none.</param>
/// <param name="Chain">For a child run, the runs above it, the first run first and its parent last; empty for a run an app started.</param>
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
    StateAddress Input,
    IReadOnlyList<string>? Capabilities = null,
    IReadOnlyList<Delegator>? Chain = null)
{
    public IReadOnlyList<string> Capabilities { get; init; } = Capabilities ?? [];

    public IReadOnlyList<Delegator> Chain { get; init; } = Chain ?? [];
}

/// <summary>
/// The payload of an <c>agent-slot</c> job: only the parent slot's id, the branch name of a fan-out branch,
/// the executions a rerun slot runs again, the roll-over mark, the address of the output a segment's root
/// continues from, and the raw seed under the reserved Workflow Input key.
/// </summary>
/// <param name="Parent">The slot whose committed output this slot continues from, or null for the root slot.</param>
/// <param name="Branch">The branch this slot runs, under its parent's committed fan-out, or null.</param>
/// <param name="Reruns">
/// For a rerun slot, the executions it runs again, oldest first: the first is the execution whose place in the
/// run it takes, and the last is the one it is gated on. Null for every other slot.
/// </param>
/// <param name="RollOver">True for the slot that rolls the run over into a new segment, from its parent's committed output.</param>
/// <param name="Continues">
/// For the root slot of a later segment, the address in that segment of the output it continues from: the
/// committed output of <paramref name="Parent"/>, which is in the segment before.
/// </param>
internal sealed record AgentSlot(
    Guid? Parent,
    string? Branch = null,
    IReadOnlyList<Guid>? Reruns = null,
    bool RollOver = false,
    StateAddress? Continues = null)
{
    public const string WireName = "agent-slot";

    /// <summary>Why an operator never requeues a slot, as the requeue refusal shows it.</summary>
    public const string RequeueRefusal =
        "An agent slot is never requeued: a requeue restarts its attempt numbers, so an attempt from its earlier life " +
        "could pass the live check of a governed effect. Rerun the node instead, which runs it as a new execution " +
        "with a fresh attempt history.";

    /// <summary>Why an operator never cancels or moves a slot by its id, as the cancel and reschedule refusals show it.</summary>
    public const string OperatorRefusal =
        "An agent slot is never cancelled or moved on its own: only a control acts on a run or a node execution of it. " +
        "Apply one with AgentOperator.ApplyControlAsync, which asks the control's gate and records the change in the " +
        "governance audit trail.";

    private static readonly byte[] SeedKeyUtf8 = Encoding.UTF8.GetBytes(WorkflowInputEnvelope.InputKey);

    /// <summary>
    /// A slot payload holding <paramref name="parent"/>, <paramref name="branch"/>, <paramref name="reruns"/>,
    /// <paramref name="rollOver"/>, <paramref name="continues"/>, and the raw <paramref name="seed"/> JSON verbatim.
    /// </summary>
    public static byte[] Payload(
        Guid? parent,
        ReadOnlySpan<byte> seed,
        string? branch = null,
        IReadOnlyList<Guid>? reruns = null,
        bool rollOver = false,
        StateAddress? continues = null)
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
            if (branch is not null)
            {
                writer.WriteString("branch", branch);
            }
            if (reruns is not null)
            {
                writer.WriteStartArray("reruns");
                foreach (var rerun in reruns)
                {
                    writer.WriteStringValue(rerun);
                }
                writer.WriteEndArray();
            }
            if (rollOver)
            {
                writer.WriteBoolean("rollOver", true);
            }
            if (continues is { } address)
            {
                writer.WriteString("continues", address.ToString());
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
