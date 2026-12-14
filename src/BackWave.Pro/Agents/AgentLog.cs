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
}
