using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// What the deployment did, as its processes saw it: claims, outcome writes and their answers, node runs,
/// signal posts, and controls. Each fact carries the trace line it happened at, so checks can order them.
/// </summary>
internal sealed class SimRecord
{
    public List<ClaimFact> Claims { get; } = [];

    public List<ReportFact> Reports { get; } = [];

    public List<LedgerRow> Ledger { get; } = [];

    public List<SignalFact> Signals { get; } = [];

    public List<ControlFact> Controls { get; } = [];

    public HashSet<Guid> CancelledWorkflows { get; } = [];

    /// <summary>Each segment that a roll-over continued from after a cancel had marked it, with the trace line of the continue.</summary>
    public List<(Guid Segment, long Line)> ContinuedAfterTheirMark { get; } = [];

    /// <summary>The applied success report of a slot: the one output it committed, or null while it has none.</summary>
    public ReportFact? Committed(Guid jobId) => Reports.FirstOrDefault(r => r.JobId == jobId && r is { Applied: true, Outcome: JobOutcome.Success });

    /// <summary>Counts the claims, outcome writes, and lease expiries, so the loop pumps again while they change.</summary>
    public long Progress { get; set; }

    public void Saw(SimProcess process, string method, object?[] arguments, object? result, DateTimeOffset now, long line)
    {
        switch (method, result)
        {
            case (nameof(IJobStore.ClaimBatchAsync), ClaimResult claim):
                Claimed(process, claim.Jobs, now, line);
                break;
            case (nameof(IJobStore.ClaimAsync), IReadOnlyList<JobRecord> jobs):
                Claimed(process, jobs, now, line);
                break;
            case (nameof(IJobStore.ReportOutcomesAsync), IReadOnlyList<OutcomeReportResult> results):
                var rows = (IReadOnlyList<OutcomeReport>)arguments[0]!;
                foreach (var row in rows)
                {
                    var applied = results.First(r => r.JobId == row.JobId).Result == OutcomeResult.Applied;
                    Reports.Add(new ReportFact(row.JobId, row.Attempt, row.Outcome, row.Output, applied, process.Name, now, line));
                }
                Progress += rows.Count;
                break;
            case (nameof(IJobStore.ReportOutcomeAsync), OutcomeResult single):
                Reports.Add(new ReportFact(
                    (Guid)arguments[0]!, (int)arguments[2]!, (JobOutcome)arguments[3]!, (ReadOnlyMemory<byte>?)arguments[7],
                    single == OutcomeResult.Applied, process.Name, now, line));
                Progress++;
                break;
            case (nameof(IJobStore.ExpireLeasesAsync), int expired) when expired > 0:
                Progress += expired;
                break;
            case (nameof(IJobStore.MarkWorkflowCancelledAsync), true):
                CancelledWorkflows.Add((Guid)arguments[0]!);
                break;
            case (nameof(IAgentControlStore.MarkWorkflowCancelledWhileActiveAsync), ControlCancelResult.Cancelled):
                CancelledWorkflows.Add((Guid)arguments[1]!);
                break;
            case (nameof(IRunContinuationStore.ContinueRunAsync), WorkflowEnqueueResult.Ok)
                when CancelledWorkflows.Contains(((RunContinuation)arguments[0]!).From):
                ContinuedAfterTheirMark.Add((((RunContinuation)arguments[0]!).From, line));
                break;
            case (nameof(IJobStore.EnqueueWorkflowAsync), WorkflowEnqueueResult.WorkflowCancelled):
                CancelledWorkflows.Add(((WorkflowDefinition)arguments[0]!).WorkflowId);
                break;
        }
    }

    private void Claimed(SimProcess process, IReadOnlyList<JobRecord> jobs, DateTimeOffset now, long line)
    {
        foreach (var job in jobs)
        {
            Claims.Add(new ClaimFact(job.JobId, job.Attempt, process.Name, now, line));
        }
        Progress += jobs.Count;
    }
}

internal sealed record ClaimFact(Guid JobId, int Attempt, string Process, DateTimeOffset At, long Line);

internal sealed record ReportFact(
    Guid JobId, int Attempt, JobOutcome Outcome, ReadOnlyMemory<byte>? Output, bool Applied, string Process, DateTimeOffset At, long Line);

/// <summary>
/// One node run, as the node itself saw it: its input state's address, the signal it consumed, and, for a
/// join, how each branch ended.
/// </summary>
/// <param name="Branches">A join's branches in name order, each as <c>name=completed:address</c>, <c>name=failed</c>, or <c>name=skipped</c>.</param>
/// <param name="PausedAfterParentRead">The attempt's process paused between its read of the controls and this run.</param>
internal sealed record LedgerRow(
    Guid RunId, Guid SlotId, string Path, int Attempt, string Node, string InputState, string? Signal, string? Branches, bool PausedAfterParentRead,
    string Process, DateTimeOffset At, long Line);

internal sealed record SignalFact(int Run, string WaitKey, string DedupeKey, AgentSignalResult Result, DateTimeOffset At, long Line);

/// <summary>
/// A control applied to or ended for run <paramref name="Run"/>. A control of an attribute has one fact for each run it
/// covers. <paramref name="Execution"/> is the execution a control of <see cref="SimControlScope.Execution"/> names.
/// </summary>
internal sealed record ControlFact(
    int Run, ControlVerb Verb, Guid ControlId, ControlAction Action, DateTimeOffset At, long Line,
    SimControlScope Scope = SimControlScope.Run, Guid? Execution = null);

internal enum ControlAction
{
    Applied,

    /// <summary>The operator lifted a drain, a disable, or a cancel, or released a quarantine.</summary>
    Ended,
}
