using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>What a governed step knows about the approval of its action when it decides.</summary>
internal abstract record ApprovalEvidence
{
    private ApprovalEvidence()
    {
    }

    /// <summary>No answer came.</summary>
    public sealed record None : ApprovalEvidence;

    /// <summary>
    /// Approval <paramref name="ApprovalId"/> of action hash <paramref name="ActionHash"/>, by <paramref name="Approver"/>,
    /// whom a check vetted at intake when <paramref name="ApproverChecked"/> is true.
    /// </summary>
    public sealed record Approved(Guid ApprovalId, string ActionHash, string Approver, bool ApproverChecked) : ApprovalEvidence;

    /// <summary>A rejection of action hash <paramref name="ActionHash"/> by <paramref name="Approver"/>, for <paramref name="Reason"/>.</summary>
    public sealed record Rejected(Guid ApprovalId, string ActionHash, string Approver, string Reason) : ApprovalEvidence;

    /// <summary>The deadline passed with no answer.</summary>
    public sealed record Expired : ApprovalEvidence;

    /// <summary>The store refused approval <paramref name="ApprovalId"/>, because a decision of another action names it.</summary>
    public sealed record Used(Guid ApprovalId) : ApprovalEvidence;
}

/// <summary>An approver's answer, as the approval signal carries it, and whether a check vetted the approver at intake.</summary>
internal sealed record ApprovalAnswer(bool Approved, string Approver, string? Reason, bool ApproverChecked);

/// <summary>The rules of approvals, as pure functions of committed data.</summary>
internal static class Approvals
{
    /// <summary>The prefix of every approval's wait key and dedupe key. No other signal may take a dedupe key with it.</summary>
    public const string KeyPrefix = "approval:";

    /// <summary>The wait key of the approval of <paramref name="actionHash"/>.</summary>
    public static string WaitKey(string actionHash) => KeyPrefix + actionHash;

    /// <summary>
    /// The dedupe key of <paramref name="approver"/>'s answer to the approval of <paramref name="actionHash"/>: the
    /// wait key and the first 128 bits of the SHA-256 of the approver, so each approver answers once.
    /// </summary>
    public static string DedupeKey(string actionHash, string approver)
        => $"{WaitKey(actionHash)}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(approver)), 0, 16).ToLowerInvariant()}";

    /// <summary>True when <paramref name="text"/> has the form of an action hash: 64 lower-case hex characters.</summary>
    public static bool IsActionHash(string? text) => text is { Length: 64 } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// The decision that asked for the approval of <paramref name="actionHash"/>, from a run's decisions in
    /// sequence order, while it waits: no Allow or Deny of its action came after it. Null when none waits.
    /// </summary>
    public static GovernanceRecord? Pending(IReadOnlyList<GovernanceRecord> runDecisions, string actionHash)
    {
        var at = runDecisions
            .Select((record, index) => (record, index))
            .LastOrDefault(r => r.record is { Decision: GovernanceDecision.RequireApproval } && r.record.ActionHash == actionHash);
        return at.record is { } request
            && !runDecisions.Skip(at.index + 1).Any(r => r.ActionId == request.ActionId && r.Decision is GovernanceDecision.Allow or GovernanceDecision.Deny)
                ? request
                : null;
    }

    /// <summary>
    /// The answers that decisions of an action turned away, from every record of the action: each RequireApproval
    /// decision that names the answer it was given.
    /// </summary>
    public static IReadOnlySet<Guid> TurnedAway(IEnumerable<GovernanceRecord> action)
        => action.Where(r => r is { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.RequireApproval, RelatedId: not null })
            .Select(r => r.RelatedId!.Value)
            .ToHashSet();

    /// <summary>
    /// The answer to the approval of <paramref name="actionHash"/> that a slot took and no decision turned away,
    /// whichever slot of the action took it, or None. The hash names the action, so an answer taken by an
    /// earlier execution of the action counts for every later one.
    /// </summary>
    public static ApprovalEvidence Taken(IReadOnlyList<InboxSignal> signals, string actionHash, IReadOnlySet<Guid> turnedAway)
        => signals.FirstOrDefault(s => s.WaitKey == WaitKey(actionHash) && s.Disposition == SignalDisposition.Consumed && !turnedAway.Contains(s.SignalId))
            is { } signal
            ? Of(signal, actionHash)
            : new ApprovalEvidence.None();

    /// <summary>The answer <paramref name="signal"/> carries for <paramref name="actionHash"/>. An answer that does not parse rejects.</summary>
    public static ApprovalEvidence Of(InboxSignal signal, string actionHash)
    {
        ApprovalAnswer? answer;
        try
        {
            answer = JsonSerializer.Deserialize(signal.Payload.Span, AgentJson.Default.ApprovalAnswer);
        }
        catch (JsonException)
        {
            answer = null;
        }
        return answer switch
        {
            { Approved: true } => new ApprovalEvidence.Approved(signal.SignalId, actionHash, answer.Approver, answer.ApproverChecked),
            { } rejected => new ApprovalEvidence.Rejected(signal.SignalId, actionHash, rejected.Approver, rejected.Reason ?? "no reason given"),
            null => new ApprovalEvidence.Rejected(signal.SignalId, actionHash, signal.Sender ?? "", "the answer does not parse"),
        };
    }

    /// <summary>The payload of an approver's answer.</summary>
    public static byte[] Answer(bool approved, string approver, string? reason, bool approverChecked)
        => JsonSerializer.SerializeToUtf8Bytes(new ApprovalAnswer(approved, approver, reason, approverChecked), AgentJson.Default.ApprovalAnswer);
}
