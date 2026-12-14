using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>How a waiting slot's sender check of a claimed signal ended.</summary>
internal abstract record SenderCheck
{
    private SenderCheck()
    {
    }

    /// <summary>The signal goes to the node.</summary>
    public sealed record Allowed : SenderCheck;

    /// <summary>The signal is refused, and the slot decides again.</summary>
    public sealed record Denied : SenderCheck;

    /// <summary>A control committed during the check ends the run.</summary>
    public sealed record Ended(RunEnd End, IReadOnlyList<string> Reasons) : SenderCheck;
}

/// <summary>The sender decision of a claimed signal, as a pure function of the app's check.</summary>
internal static class SignalRules
{
    /// <summary>
    /// What the app's sender check decided: no check allows, true allows, false denies, and a check that
    /// threw denies.
    /// </summary>
    public static PolicyVerdict SenderVerdict(InboxSignal signal, bool configured, bool allowed, string? failure)
    {
        var sender = signal.Sender is null ? "no sender" : $"sender '{signal.Sender}'";
        return (configured, allowed, failure) switch
        {
            (false, _, _) => new(GovernanceDecision.Allow, "no-sender-check", $"No sender check is configured, so {sender} is taken as posted.", null, null, []),
            (_, _, { } threw) => new(GovernanceDecision.Deny, "sender-check-failed", $"The sender check {threw}, which denies {sender}.", null, null, []),
            (_, true, _) => new(GovernanceDecision.Allow, "sender-allowed", $"The sender check allowed {sender}.", null, null, []),
            _ => new(GovernanceDecision.Deny, "sender-denied", $"The sender check refused {sender}.", null, null, []),
        };
    }
}

internal sealed partial class AgentSlotRunner
{
    /// <summary>
    /// Checks the sender of the signal a waiting slot claimed, before the node runs, and records the decision.
    /// It reads the controls fresh first, and a cancel or a drain ends the run there. The record is written
    /// only while this attempt is live and the controls it read are current; when they moved, it reads them
    /// again and decides again. A later attempt reads the recorded decision back, so a signal is judged once.
    /// </summary>
    private async ValueTask<SenderCheck> CheckSenderAsync(
        IJobStore store, AgentSeed seed, Guid workflowId, JobContext context, InboxSignal signal, ControlSubject subject, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var audit = (IGovernanceAuditStore)store;
        for (var round = 1; ; round++)
        {
            var controls = await AgentControlSnapshot.For((IAgentControlStore)store).ReadAsync(clock, fresh: true, cancellationToken).ConfigureAwait(false);
            var control = AgentControlRules.Decide(ControlPoint.NodeStart, subject, controls.Active);
            if (AgentRuns.EndOf(control) is { } end)
            {
                return new SenderCheck.Ended(end, control.Reasons);
            }
            var verdict = await AskSenderCheckAsync(seed, signal, cancellationToken).ConfigureAwait(false);
            var decision = AgentGovernance.SignalDecision(
                seed, workflowId, context.JobId, context.Attempt, signal, controls.Epoch, verdict, store.Bounds);
            var written = await audit.RecordDecisionAsync(decision, clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (written == GovernanceWriteResult.AlreadyRecorded)
            {
                var recorded = (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = decision.RecordId, Limit = 1 }, cancellationToken)
                    .ConfigureAwait(false)).Single().Record;
                verdict = AgentGovernance.VerdictOf(recorded);
            }
            else if (written == GovernanceWriteResult.AttemptNotLive)
            {
                throw new InvalidOperationException(
                    $"Agent run {seed.RunId}: waiting slot {context.JobId} attempt {context.Attempt} is not live, so it takes no signal.");
            }
            else if (written == GovernanceWriteResult.EpochMoved)
            {
                if (round == MaxDecisions)
                {
                    throw new InvalidOperationException(
                        $"Agent run {seed.RunId}: the controls moved under each of {MaxDecisions} sender decisions of waiting slot {context.JobId}; the attempt is retried.");
                }
                continue;
            }
            return verdict.Decision == GovernanceDecision.Allow ? new SenderCheck.Allowed() : new SenderCheck.Denied();
        }
    }

    /// <summary>What the app's <see cref="AgentsBuilder.CheckSignal"/> says about <paramref name="signal"/>, read now.</summary>
    private async ValueTask<PolicyVerdict> AskSenderCheckAsync(AgentSeed seed, InboxSignal signal, CancellationToken cancellationToken)
    {
        if (catalog.CheckSignal is not { } check)
        {
            return SignalRules.SenderVerdict(signal, configured: false, allowed: false, failure: null);
        }
        try
        {
            var allowed = await check(new AgentSignalRequest(seed.RunId, signal.WaitKey, signal.DedupeKey, signal.Sender), cancellationToken)
                .ConfigureAwait(false);
            return SignalRules.SenderVerdict(signal, configured: true, allowed, failure: null);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return SignalRules.SenderVerdict(signal, configured: true, allowed: false, failure: $"threw {exception.GetType().Name}");
        }
    }
}
