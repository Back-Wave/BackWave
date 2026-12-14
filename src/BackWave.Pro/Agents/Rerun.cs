using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>What a rerun request did.</summary>
public enum AgentRerunOutcome
{
    /// <summary>
    /// The execution is cancelled cooperatively and its rerun slot waits for it to end. If it ends cancelled or
    /// failed, the rerun runs its node again from the same checkpoint with a fresh attempt budget; if it
    /// succeeds anyway, the rerun does nothing. A repeat of the request returns this again, with the same rerun.
    /// </summary>
    Requested,

    /// <summary>The execution had already succeeded, so the run went on from its output and there is nothing to rerun.</summary>
    EndedFirst,

    /// <summary>No slot of an agent run has this id.</summary>
    NotFound,

    /// <summary>The execution has not run yet, so it has nothing to rerun.</summary>
    NotStarted,

    /// <summary>
    /// The execution does not run a node from a checkpoint that a rerun can repeat: a fan-out branch, whose join
    /// would not wait for the rerun; a waiting slot, whose claimed signal belongs to it; or a pass-through slot.
    /// </summary>
    NotRerunnable,

    /// <summary>A cancel holds the run, or the execution was cancelled.</summary>
    Cancelled,

    /// <summary>A quarantine holds the run. Release it first.</summary>
    Quarantined,

    /// <summary>The execution's lineage was already rerun <see cref="AgentsBuilder.MaxReruns"/> times.</summary>
    LimitReached,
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

    /// <summary>The execution had already ended in failure before the cancel reached it. The rerun runs it again.</summary>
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
    /// <summary>What a rerun request for <paramref name="target"/> does.</summary>
    public static AgentRerunOutcome Decide(JobRecord target, SlotWork work, AgentControlDecision atRequest, int lineage, int maxReruns)
        => throw new NotImplementedException();

    /// <summary>How the execution a rerun names ended.</summary>
    public static RerunResolution Resolution(JobRecord rerunOf) => throw new NotImplementedException();

    /// <summary>True when a rerun runs the node again after its execution ended in <paramref name="state"/>.</summary>
    public static bool RunsAgain(JobState? state) => throw new NotImplementedException();
}
