using BackWave.Diagnostics;
using BackWave.Storage;
using Microsoft.Extensions.Hosting;

namespace BackWave.Hosting;

internal sealed class BackWaveMetricsService(IJobStore store, PurgeRetention retention, TimeProvider clock) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IReadOnlyList<QueueStateCount> depths = [];
        IReadOnlyList<PurgeWalkStatus> walks = [];
        using var registration = BackWaveDiagnostics.RegisterQueueDepthSource(() => depths);
        using var walkRegistration = BackWaveDiagnostics.RegisterPurgeWalkSource(
            () => retention.SinceWrap(walks, clock.GetUtcNow()));
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                depths = await RefreshOrKeepAsync(token => store.CountJobsAsync(token), depths, stoppingToken)
                    .ConfigureAwait(false);
                if (!retention.IsEmpty)
                {
                    walks = await RefreshOrKeepAsync(token => store.ListPurgeWalksAsync(token), walks, stoppingToken)
                        .ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Runs to completion, so a host that disposes without a stop does not log it as a failure. Some
            // stores report a count the stop cut short as a provider error, not as a cancellation.
        }
    }

    private static async Task<T> RefreshOrKeepAsync<T>(
        Func<CancellationToken, ValueTask<T>> read, T last, CancellationToken stoppingToken)
    {
        try
        {
            return await read(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            return last;
        }
    }
}
