using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>Rerun slot <paramref name="Slot"/>, which runs again the node of execution <paramref name="Of"/>.</summary>
internal sealed record RerunLink(Guid Slot, Guid Of);

/// <summary>What a rerun request did.</summary>
public enum AgentRerunOutcome
{
    /// <summary>
    /// The execution is cancelled cooperatively and its rerun slot waits for it to end. If it ends cancelled or
    /// failed, the rerun runs its node again from the same checkpoint with a fresh attempt budget. If it succeeds
    /// anyway, the rerun does nothing and the run goes on from its output, but every effect the execution proposed
    /// is denied with reason code <c>rerun-requested</c>, for good: a later approval or a lifted hold never sends
    /// it. A repeat of the request returns this again, with the same rerun.
    /// </summary>
    Requested,

    /// <summary>The execution had already succeeded, so the run went on from its output and there is nothing to rerun.</summary>
    EndedFirst,

    /// <summary>No slot of an agent run has this id.</summary>
    NotFound,

    /// <summary>
    /// The execution has not run yet, so it has nothing to rerun. A slot that waits for a signal or an approval is
    /// one; the wait and its pending approval stay as they are.
    /// </summary>
    NotStarted,

    /// <summary>
    /// The execution does not run a node from a checkpoint that a rerun can repeat: a fan-out branch, whose join
    /// would not wait for the rerun; a waiting slot, whose claimed signal belongs to it; a start slot, whose child
    /// run belongs to it; or a pass-through slot.
    /// </summary>
    NotRerunnable,

    /// <summary>A cancel holds the run, or the execution was cancelled.</summary>
    Cancelled,

    /// <summary>A quarantine holds the run. Release it first.</summary>
    Quarantined,

    /// <summary>
    /// A drain covers the node, so its rerun would only end the run drained. Nothing is cancelled; the execution
    /// runs on, and the drain ends the run after it.
    /// </summary>
    Draining,

    /// <summary>The execution's lineage was already rerun <see cref="AgentsBuilder.MaxReruns"/> times.</summary>
    LimitReached,

    /// <summary>
    /// The execution is in a segment the run already rolled over from: the run goes on in a later segment, so a
    /// rerun there could never carry the run on. Nothing is recorded or cancelled.
    /// </summary>
    SegmentClosed,
}

/// <summary>The answer to a rerun request for one execution.</summary>
/// <param name="ExecutionId">The execution the request named.</param>
/// <param name="Outcome">What the request did.</param>
/// <param name="RerunId">The rerun's execution id when the outcome is <see cref="AgentRerunOutcome.Requested"/>, else null.</param>
/// <param name="Reason">Why, in words, when the request was refused.</param>
public sealed record AgentRerunResult(Guid ExecutionId, AgentRerunOutcome Outcome, Guid? RerunId = null, string? Reason = null);

/// <summary>How the execution a rerun names ended, as its <see cref="GovernanceRecordKind.RerunResolved"/> record states it.</summary>
public enum RerunResolution
{
    /// <summary>The node stopped on its cancellation token. The rerun runs it again.</summary>
    TokenHonored,

    /// <summary>The node ignored its token and succeeded. The run goes on from its output and the rerun does nothing.</summary>
    ReturnedAfterRequest,

    /// <summary>
    /// The execution had already ended before the request reached it. After a failure, the rerun runs it again.
    /// After a success (<see cref="AgentRerunOutcome.EndedFirst"/>), the run went on from its output and nothing reruns.
    /// </summary>
    EndedBeforeRequest,

    /// <summary>
    /// The store ended the execution cancelled before its handler returned: between attempts, at its lease's
    /// expiry, at its host's clean stop, or over a failure. The rerun runs it again.
    /// </summary>
    CancelOrShutdownWon,
}

/// <summary>The decisions of a rerun, as pure functions of committed data.</summary>
internal static class RerunRules
{
    /// <summary>
    /// The actor of the Core cancel a rerun request sends. It is fixed, so the terminal cause of an execution
    /// cancelled between attempts never reads as <see cref="Driver.NodeEvent.ExecutionCancelled.OperatorCancel"/>,
    /// whatever the operator is named; the operator is on the request's governance record.
    /// </summary>
    public const string CancelActor = "agent-rerun";

    /// <summary>
    /// What a rerun request for <paramref name="target"/>, which does <paramref name="work"/>, does under the
    /// controls as they decide at the node start of its rerun slot, when its lineage was rerun <paramref name="lineage"/> times.
    /// The first that applies wins: a target in a segment the run rolled over from refuses; a succeeded execution
    /// ended first; a cancelled one, or a cancel of the run, refuses; so do a quarantine and a drain; a slot that
    /// has not run has nothing to rerun; only a node or a governed step reruns; and the cap refuses.
    /// </summary>
    public static AgentRerunOutcome Decide(
        JobRecord target, bool inClosedSegment, SlotWork work, AgentControlDecision atRequest, int lineage, int maxReruns)
        => (target, atRequest.Mode) switch
        {
            _ when inClosedSegment => AgentRerunOutcome.SegmentClosed,
            ({ State: JobState.Succeeded }, _) => AgentRerunOutcome.EndedFirst,
            ({ State: JobState.Cancelled }, _) or (_, AgentControlMode.Cancel) => AgentRerunOutcome.Cancelled,
            (_, AgentControlMode.Quarantine) => AgentRerunOutcome.Quarantined,
            (_, AgentControlMode.Drain) => AgentRerunOutcome.Draining,
            ({ State: JobState.AwaitingParent } or { State: JobState.Scheduled, Attempt: 0 }, _) => AgentRerunOutcome.NotStarted,
            _ when work is not (SlotWork.RunNode or SlotWork.Govern) => AgentRerunOutcome.NotRerunnable,
            _ when lineage >= maxReruns => AgentRerunOutcome.LimitReached,
            _ => AgentRerunOutcome.Requested,
        };

    /// <summary>How the execution a rerun names ended, from its terminal job.</summary>
    public static RerunResolution Resolution(JobRecord rerunOf) => rerunOf switch
    {
        { State: JobState.Succeeded } => RerunResolution.ReturnedAfterRequest,
        { State: JobState.Cancelled, TerminalCause: Driver.NodeEvent.ExecutionCancelled.OperatorCancel } => RerunResolution.TokenHonored,
        { State: JobState.Cancelled } => RerunResolution.CancelOrShutdownWon,
        _ => RerunResolution.EndedBeforeRequest,
    };

    /// <summary>True when a rerun runs the node again after its execution ended in <paramref name="state"/>: any end but a success.</summary>
    public static bool RunsAgain(JobState? state) => state is JobState.Cancelled or JobState.DeadLettered or JobState.Quarantined;
}
