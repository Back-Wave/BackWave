using BackWave.Agents.Simulation.Harness;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

internal static class SummaryAgreement
{
    /// <summary>
    /// Whether <paramref name="row"/> holds what run <paramref name="run"/> reads now. <paramref name="waitingSince"/>
    /// is when the live projection of the run began its wait, which <see cref="AgentRun"/> does not show.
    /// </summary>
    public static Finding? Check(int index, AgentRun run, DateTimeOffset? waitingSince, RunSummaryValues? row)
    {
        if (row is null)
        {
            return new Finding(InvariantId.SummaryAgreesWithRun, $"r{index}", $"r{index}: the run has no summary row");
        }
        var attention = run.Status == AgentRunStatus.Failed
            || (run.Status == AgentRunStatus.Waiting
                && run.Wait?.Reason is AgentWaitReason.Approval or AgentWaitReason.Paused or AgentWaitReason.Quarantined or AgentWaitReason.BudgetExhausted);
        var expected = Describe(
            run.RunId, run.Segments[^1], run.Agent, run.Version, run.Principal, run.Subject, run.ParentRunId, (int)run.Status, (int?)run.Wait?.Reason,
            waitingSince, attention, run.Totals.NodeExecutions, run.StartedAt, run.EndedAt);
        var actual = Describe(
            row.RunId, row.Segment, row.Agent, row.Version, row.Principal, row.Subject, row.ParentRunId, row.Status, row.WaitReason, row.WaitingSince,
            row.Attention, row.NodeExecutions, row.StartedAt, row.EndedAt);
        if (expected != actual)
        {
            return new Finding(InvariantId.SummaryAgreesWithRun, $"r{index}", $"r{index}: the run reads {expected}, its summary row holds {actual}");
        }
        if (!ReasonAgrees(run.FailureReason, row.FailureReason))
        {
            return new Finding(
                InvariantId.SummaryAgreesWithRun, $"r{index}", $"r{index}: the run failed with '{run.FailureReason}', its summary row holds '{row.FailureReason}'");
        }
        return null;
    }

    private static bool ReasonAgrees(string? live, string? kept) => (live, kept) switch
    {
        (null, null) => true,
        ({ Length: <= RunSummaryValues.MaxFailureReasonLength }, _) => live == kept,
        (_, { Length: RunSummaryValues.MaxFailureReasonLength or RunSummaryValues.MaxFailureReasonLength - 1 }) => live!.StartsWith(kept, StringComparison.Ordinal),
        _ => false,
    };

    private static string Describe(
        Guid runId, Guid segment, string agent, int version, string? principal, string? subject, Guid? parent, int status, int? wait,
        DateTimeOffset? waitingSince, bool attention, int nodes, DateTimeOffset startedAt, DateTimeOffset? endedAt)
        => $"run {runId:N} segment {segment:N} {agent} v{version} principal '{principal}' subject '{subject}' parent {parent:N} status {status} " +
           $"wait {wait} since {waitingSince:O} attention {attention} nodes {nodes} started {startedAt:O} ended {endedAt:O}";
}
