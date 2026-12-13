using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

internal static partial class AgentLog
{
    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning,
        Message = "BackWave Agents could not delete the controls of runs that are gone; it tries again in an hour.")]
    internal static partial void ControlCleanupFailed(ILogger logger, Exception exception);
}
