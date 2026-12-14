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

    /// <summary>Approval <paramref name="ApprovalId"/> of action hash <paramref name="ActionHash"/>, by <paramref name="Approver"/>.</summary>
    public sealed record Approved(Guid ApprovalId, string ActionHash, string Approver) : ApprovalEvidence;

    /// <summary>A rejection of action hash <paramref name="ActionHash"/> by <paramref name="Approver"/>, for <paramref name="Reason"/>.</summary>
    public sealed record Rejected(Guid ApprovalId, string ActionHash, string Approver, string Reason) : ApprovalEvidence;

    /// <summary>The deadline passed with no answer.</summary>
    public sealed record Expired : ApprovalEvidence;

    /// <summary>The store refused approval <paramref name="ApprovalId"/>, because a decision of another action names it.</summary>
    public sealed record Used(Guid ApprovalId) : ApprovalEvidence;
}

/// <summary>The rules of approvals, as pure functions of committed data.</summary>
internal static class Approvals
{
    public static string WaitKey(string actionHash) => throw new NotSupportedException();

    public static GovernanceRecord? Pending(IReadOnlyList<GovernanceRecord> runDecisions, string actionHash) => throw new NotSupportedException();

    public static ApprovalEvidence Taken(IReadOnlyList<InboxSignal> signals, string actionHash) => throw new NotSupportedException();

    public static ApprovalEvidence Of(InboxSignal signal, string actionHash) => throw new NotSupportedException();

    public static byte[] Answer(bool approved, string approver, string? reason) => throw new NotSupportedException();
}
