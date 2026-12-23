using System.Text;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

internal sealed record AuditDetail(string Text, bool Json);

internal sealed record AuditRow(GovernanceRecordRow Row, string Tone, string What, Guid? Execution, AuditDetail? Detail);

internal sealed record AuditView
{
    public const string Gate = nameof(AgentControlGates.AuthorizeViewGovernance);

    public IReadOnlyList<AuditRow> Rows { get; init; } = [];

    public bool Denied { get; init; }

    public bool Unset { get; init; }

    public string? DetailHidden { get; init; }

    public long? Next { get; init; }

    public bool Paged { get; init; }

    public int TextLimit { get; init; } = int.MaxValue;
}

internal static class AgentAuditText
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static AuditRow Row(GovernanceRecordRow row, IReadOnlySet<Guid> slots, bool showDetail)
    {
        var record = row.Record;
        return new(
            row, Tone(record), What(record), record.ExecutionId is { } execution && slots.Contains(execution) ? execution : null,
            showDetail && record.Detail is { Length: > 0 } detail ? Decode(detail) : null);
    }

    public static string Tone(GovernanceRecord record) => record.Kind switch
    {
        GovernanceRecordKind.EffectDecision => record.Decision switch
        {
            GovernanceDecision.Allow => "green",
            GovernanceDecision.Deny => "red",
            _ => "amber",
        },
        GovernanceRecordKind.Outcome => "green",
        GovernanceRecordKind.ControlChange when record.Outcome == "Lifted" => "green",
        GovernanceRecordKind.OutcomeUnknown or GovernanceRecordKind.ControlChange => "red",
        GovernanceRecordKind.BudgetEvent => "wave",
        GovernanceRecordKind.SignalDecision when record.Decision == GovernanceDecision.Deny => "red",
        _ => "navy",
    };

    public static string What(GovernanceRecord record)
    {
        var effect = record.Effect ?? "the effect";
        return record.Kind switch
        {
            GovernanceRecordKind.RunStarted => $"run started on {record.Agent} v{record.DefinitionVersion}",
            GovernanceRecordKind.EffectDecision => Decided(effect, record),
            GovernanceRecordKind.Outcome => $"{effect} dispatched: {Lower(record.Outcome)}",
            GovernanceRecordKind.OutcomeUnknown => $"{effect} outcome unknown: its attempt ended before it recorded one",
            GovernanceRecordKind.SignalDecision => $"signal {Signal(record.Resource)}: sender {(record.Decision == GovernanceDecision.Allow ? "allowed" : "denied")}"
                + Code(record.ReasonCode),
            GovernanceRecordKind.ControlChange => $"{record.ReasonCode} {Lower(record.Outcome)} on {record.Resource}",
            GovernanceRecordKind.BudgetEvent => $"budget event{Code(record.ReasonCode)}",
            GovernanceRecordKind.RerunRequested => $"rerun requested: {Lower(record.Outcome)}",
            GovernanceRecordKind.RerunResolved => $"rerun resolved: {Lower(record.Outcome)}{Code(record.ReasonCode)}",
            _ => $"grant change{Code(record.ReasonCode)}",
        };
    }

    public static string ActorKind(GovernanceActorKind? kind) => kind?.ToString().ToLowerInvariant() ?? "";

    public static AuditDetail Decode(byte[] detail)
    {
        string text;
        try
        {
            text = Strict.GetString(detail);
        }
        catch (DecoderFallbackException)
        {
            return new($"{detail.Length:N0} bytes that are not UTF-8 text", Json: false);
        }
        try
        {
            using var document = JsonDocument.Parse(text);
            return new(JsonSerializer.Serialize(document.RootElement, Pretty), Json: true);
        }
        catch (JsonException)
        {
            return new(text, Json: false);
        }
    }

    private static string Decided(string effect, GovernanceRecord record)
    {
        var word = record.Decision switch
        {
            GovernanceDecision.Allow => "allowed",
            GovernanceDecision.Deny => "denied",
            GovernanceDecision.RequireApproval => "sent for approval",
            GovernanceDecision.Held => "held",
            _ => "decided",
        };
        return $"{effect} {word}{(record.ReasonCode == word ? "" : Code(record.ReasonCode))}";
    }

    private static string Code(string? reasonCode) => reasonCode is { Length: > 0 } code ? $" · {code}" : "";

    private static string Lower(string? text) => text?.ToLowerInvariant() ?? "-";

    private static string Signal(string? waitKey) => waitKey is { } key && key.StartsWith("approval:", StringComparison.Ordinal)
        ? "approval:" + ShortHash(key["approval:".Length..])
        : waitKey ?? "-";
}
