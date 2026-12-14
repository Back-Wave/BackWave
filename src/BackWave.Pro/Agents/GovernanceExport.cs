using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

/// <summary>
/// A sink for the governance audit trail, such as a SIEM or a write-once archive. Add it with
/// <see cref="AgentsBuilder.AddAuditExporter{TExporter}"/>. BackWave sends it every record at least once, in
/// ascending sequence, a batch at a time. A batch can arrive again after a crash, a timeout, or a lost lease, and
/// an exporter that an operator removed and a host adds again starts over and gets every kept record again. So
/// the sink must de-duplicate by <see cref="GovernanceRecord.RecordId"/>: store each record under it and drop a
/// record you already hold. It resolves from DI in a new scope for each batch.
/// </summary>
public interface IGovernanceAuditExporter
{
    /// <summary>
    /// Sends one batch to the sink. Return only when the sink holds every record of it. Throw to keep the batch:
    /// the export cursor stays where it is, and the next poll sends the same batch again. A record is never
    /// skipped or dead-lettered.
    /// </summary>
    /// <param name="records">
    /// The records, in ascending sequence. Each carries its protected <see cref="GovernanceRecord.Detail"/> only
    /// when the registration opted in with <c>includeDetail</c>; otherwise the detail is null.
    /// </param>
    /// <param name="cancellationToken">Cancelled at <see cref="GovernanceExportOptions.Timeout"/> and when the host stops.</param>
    /// <returns>A task that completes when the sink holds the batch.</returns>
    ValueTask ExportAsync(IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken);
}

/// <summary>How the export pump sends governance records to the exporters, set on <see cref="AgentsBuilder.AuditExport"/>.</summary>
public sealed class GovernanceExportOptions
{
    /// <summary>The most records in one batch. Defaults to 100; the store may send fewer.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How long the pump waits to claim again after an exporter has nothing new or fails. Defaults to 5 seconds;
    /// at most 1 hour.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long one batch may take. A batch that takes longer counts as failed, and the pump goes on without
    /// waiting for it. Defaults to 30 seconds; at most 1 hour.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a claim holds an exporter, so only one process sends its batches at a time. It must be longer
    /// than <see cref="Timeout"/>. Defaults to 2 minutes; at most 1 day.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    internal static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(1);

    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(1);

    internal static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromDays(1);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1, nameof(BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero, nameof(PollInterval));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PollInterval, MaxPollInterval, nameof(PollInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Timeout, TimeSpan.Zero, nameof(Timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Timeout, MaxTimeout, nameof(Timeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, Timeout, nameof(LeaseDuration));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseDuration, MaxLeaseDuration, nameof(LeaseDuration));
    }
}

/// <summary>
/// An exporter added in <c>UseAgents</c>: its id, which names its cursor in the store, its type, and whether it
/// gets the protected detail.
/// </summary>
internal sealed record RegisteredExporter(string ExporterId, Type ExporterType, bool IncludeDetail)
{
    /// <summary>The records as this exporter may see them: without their detail unless it opted in.</summary>
    public IReadOnlyList<GovernanceRecordRow> Visible(IReadOnlyList<GovernanceRecordRow> records)
        => IncludeDetail ? records : [.. records.Select(row => row with { Record = row.Record with { Detail = null } })];
}

/// <summary>
/// The export pump, one per process. Each exporter has its own loop, so a slow sink never holds another: claim
/// a batch under the exporter's lease, send it in a new DI scope within the timeout, and report it. A batch
/// that fails is not reported, so the cursor holds and the next claim sends it again. An exporter has at most
/// one send that outlived its timeout, and the loop claims nothing for it until that send returns. A poll that finds
/// that send still running logs, once for the send, that it has not returned one poll after its token was cancelled.
/// </summary>
internal sealed class GovernanceExportService(
    IGovernanceAuditStore audit, IServiceScopeFactory scopes, IReadOnlyList<RegisteredExporter> exporters, GovernanceExportOptions options,
    TimeProvider clock, ILogger<GovernanceExportService> logger) : BackgroundService
{
    private readonly string _workerId = $"{Environment.MachineName}:audit-export:{Guid.NewGuid():N}";

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(exporters.Select(exporter => Task.Run(() => PumpAsync(exporter, stoppingToken), CancellationToken.None)));

    private async Task PumpAsync(RegisteredExporter exporter, CancellationToken stoppingToken)
    {
        var abandoned = Task.CompletedTask;
        var stillRunsLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var again = false;
            if (abandoned.IsCompleted)
            {
                stillRunsLogged = false;
                try
                {
                    (again, abandoned) = await ExportBatchAsync(exporter, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    AgentLog.AuditExportFailed(logger, exception, exporter.ExporterId);
                }
            }
            else if (!stillRunsLogged)
            {
                AgentLog.AuditExportStillRuns(logger, exporter.ExporterId, options.PollInterval);
                stillRunsLogged = true;
            }
            if (!again)
            {
                try
                {
                    await Task.Delay(options.PollInterval, clock, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Claims, sends, and reports one batch. Returns whether a full turn went through, so the next batch may
    /// follow at once, and the send, which still runs when the sink ignored its token past the timeout.
    /// </summary>
    private async Task<(bool Again, Task Send)> ExportBatchAsync(RegisteredExporter exporter, CancellationToken stoppingToken)
    {
        var claim = await audit.ClaimGovernanceExportAsync(
            new GovernanceExportClaimRequest(exporter.ExporterId, _workerId, options.BatchSize, options.LeaseDuration, clock.GetUtcNow()),
            stoppingToken).ConfigureAwait(false);
        if (claim.Records.Count == 0)
        {
            return (false, Task.CompletedTask);
        }
        var (sent, send) = await SendAsync(exporter, exporter.Visible(claim.Records), stoppingToken).ConfigureAwait(false);
        if (!sent)
        {
            return (false, send);
        }
        var report = await audit.ReportGovernanceExportAsync(exporter.ExporterId, _workerId, claim.Records[^1].Sequence, clock.GetUtcNow(), stoppingToken)
            .ConfigureAwait(false);
        return (report == GovernanceExportReportResult.Applied, send);
    }

    /// <summary>
    /// Sends a batch within the timeout. A sink that ignores its token past the timeout is left running, and the
    /// pump claims nothing for this exporter until it returns, so the lease lapses and another process can take
    /// the exporter over. Waiting for it here would also stop the host from stopping.
    /// </summary>
    private async Task<(bool Sent, Task Send)> SendAsync(
        RegisteredExporter exporter, IReadOnlyList<GovernanceRecordRow> records, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var token = deadline.Token;
        var send = Task.Run(
            async () =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var sink = (IGovernanceAuditExporter)scope.ServiceProvider.GetRequiredService(exporter.ExporterType);
                await sink.ExportAsync(records, token).ConfigureAwait(false);
            },
            CancellationToken.None);
        var first = await Task.WhenAny(send, Task.Delay(options.Timeout, clock, token)).ConfigureAwait(false);
        await deadline.CancelAsync().ConfigureAwait(false);
        if (first != send || stoppingToken.IsCancellationRequested)
        {
            _ = send.ContinueWith(
                t => AgentLog.AuditExportFailed(logger, t.Exception!, exporter.ExporterId),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            stoppingToken.ThrowIfCancellationRequested();
            AgentLog.AuditExportTimedOut(logger, exporter.ExporterId, options.Timeout);
            return (false, send);
        }
        try
        {
            await send.ConfigureAwait(false);
            return (true, send);
        }
        catch (Exception exception)
        {
            AgentLog.AuditExportFailed(logger, exception, exporter.ExporterId);
            return (false, send);
        }
    }
}
