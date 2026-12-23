using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

internal static partial class AgentLog
{
    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning,
        Message = "BackWave Agents could not delete the controls of runs that are gone; it tries again in an hour.")]
    internal static partial void ControlCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Warning,
        Message = "BackWave Agents started run {RunId} but could not check for a cancel that committed during the start; the control sweep and the node start still apply it.")]
    internal static partial void StartCancelCheckFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3103, Level = LogLevel.Warning,
        Message = "BackWave Agents could not delete the governance records past their retention; it tries again in an hour.")]
    internal static partial void GovernancePurgeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3104, Level = LogLevel.Warning,
        Message = "BackWave Agents started run {RunId} but could not write its RunStarted governance record; its first node writes it.")]
    internal static partial void RunStartedRecordFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3120, Level = LogLevel.Warning,
        Message = "BackWave Agents could not export a batch of governance records to exporter {ExporterId}; its cursor holds, and it sends the same batch again.")]
    internal static partial void AuditExportFailed(ILogger logger, Exception exception, string exporterId);

    [LoggerMessage(EventId = 3121, Level = LogLevel.Warning,
        Message = "Governance audit exporter {ExporterId} did not finish a batch within {Timeout}; its cancellation token is cancelled, its cursor holds, and it is sent the same batch again.")]
    internal static partial void AuditExportTimedOut(ILogger logger, string exporterId, TimeSpan timeout);

    [LoggerMessage(EventId = 3105, Level = LogLevel.Warning,
        Message = "BackWave Agents could not record the unknown outcomes of dispatched effects whose attempts ended; it tries again in an hour.")]
    internal static partial void DispatchSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3122, Level = LogLevel.Error,
        Message = "Governance audit exporter {ExporterId} has not returned {PollInterval} after its cancellation token was cancelled. The pump claims no batch for it until it returns, and its lease lapses if it keeps running.")]
    internal static partial void AuditExportStillRuns(ILogger logger, string exporterId, TimeSpan pollInterval);

    [LoggerMessage(EventId = 3106, Level = LogLevel.Warning,
        Message = "BackWave Agents cancelled child run {RunId} but could not report its end to the run above it; the child's watch reports it.")]
    internal static partial void ChildReportFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3107, Level = LogLevel.Warning,
        Message = "BackWave Agents could not enqueue the check of a child run's end after an attempt of slot {SlotId} failed; the child's watch reports the end.")]
    internal static partial void ChildEndProbeFailed(ILogger logger, Exception exception, Guid slotId);

    [LoggerMessage(EventId = 3110, Level = LogLevel.Warning,
        Message = "BackWave Agents could not charge the budget reservations of attempts that ended without settling; it tries again in an hour.")]
    internal static partial void BudgetReclaimFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3111, Level = LogLevel.Warning,
        Message = "BackWave Agents run {RunId} dispatched effect '{Effect}', and what it spent could not be read, so it was charged its bound. {Reason}")]
    internal static partial void ActualUnreadable(ILogger logger, Guid runId, string effect, string reason);

    [LoggerMessage(EventId = 3112, Level = LogLevel.Warning,
        Message = "BackWave Agents run {RunId} freed budget but could not resume the runs that budget holds; they resume at its next settle or change.")]
    internal static partial void BudgetResumeFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3113, Level = LogLevel.Warning,
        Message = "BackWave Agents run {RunId} decided an effect it waited to have approved but could not expire the answers it did not take; they expire at their retention.")]
    internal static partial void UnusedAnswersNotExpired(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3114, Level = LogLevel.Warning,
        Message = "BackWave Agents run {RunId} decided an effect before an approver's answer to it was stored, and the answer could not be expired; it expires when the run's step expires it or at its retention.")]
    internal static partial void LateAnswerNotExpired(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3115, Level = LogLevel.Warning,
        Message = "BackWave Agents could not refresh the run summaries in this pass; the next pass tries again, so the runs list lags until then.")]
    internal static partial void RunSummaryPassFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3116, Level = LogLevel.Warning,
        Message = "BackWave Agents could not refresh the summary of run {RunId}; it stays as it was until a later pass reads the run. This host logs it once for the run until a refresh of it succeeds.")]
    internal static partial void RunSummaryRefreshFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 3117, Level = LogLevel.Warning,
        Message = "BackWave Agents could not reconcile the run summaries with the runs; it tries again in an hour, and until then the runs list can miss a run that a node of an earlier version started, or keep one it deleted.")]
    internal static partial void RunSummaryReconcileFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3118, Level = LogLevel.Warning,
        Message = "BackWave Agents could not write the last run changes of this host for the runs list as the host stopped; those runs list as they were until their summaries go stale or, for a change that ended a slot, until the hourly reconcile finds them.")]
    internal static partial void RunMarksAtStopNotWritten(ILogger logger, Exception exception);
}
