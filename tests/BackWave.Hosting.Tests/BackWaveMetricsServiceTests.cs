using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackWave.Hosting.Tests;

public class BackWaveMetricsServiceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task DisposingAHostWithoutAStop_LogsNoFailure_AndRequestsNoStop()
    {
        var store = new FaultableStore(new InMemoryJobStore());
        var logs = new CapturingLoggerProvider();
        var host = BuildHost(store, logs);
        await host.StartAsync();
        await store.CountEntered.WaitAsync(TestTimeout);
        var metrics = MetricsService(host);
        var stopRequested = false;
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
            .Register(() => stopRequested = true);

        host.Dispose();
        await metrics.ExecuteTask!.WaitAsync(TestTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        // The host logs only when the task does not run to completion, and it logs a beat later, so the
        // status is the deterministic check and the wait gives a regression time to reach the log.
        Assert.True(metrics.ExecuteTask.IsCompletedSuccessfully, $"the metrics service ended {metrics.ExecuteTask.Status}");
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.False(stopRequested);
    }

    [Fact]
    public async Task AStopThatCutsACountShort_LogsNoFailure_EvenWhenTheStoreThrowsNoCancellationException()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { CountsFaultOnCancellation = true };
        var logs = new CapturingLoggerProvider();
        using var host = BuildHost(store, logs);
        await host.StartAsync();
        await store.CountEntered.WaitAsync(TestTimeout);
        var metrics = MetricsService(host);

        await host.StopAsync();

        Assert.True(metrics.ExecuteTask!.IsCompletedSuccessfully, $"the metrics service ended {metrics.ExecuteTask.Status}");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task ACountFault_WithNoStop_KeepsTheServiceRunning_AndTheHostUp()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { CountFaults = 1 };
        var logs = new CapturingLoggerProvider();
        using var host = BuildHost(store, logs);
        await host.StartAsync();
        await store.CountEntered.WaitAsync(TestTimeout);
        var metrics = MetricsService(host);
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        Assert.Equal(0, store.CountFaults);
        await Task.Delay(100);

        Assert.False(metrics.ExecuteTask!.IsCompleted);
        Assert.False(stopping.IsCancellationRequested);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        await host.StopAsync();
    }

    private static BackWaveMetricsService MetricsService(IHost host)
        => host.Services.GetServices<IHostedService>().OfType<BackWaveMetricsService>().Single();

    private static IHost BuildHost(IJobStore store, ILoggerProvider logs)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBackWave(backwave => backwave.UseStore(store).UseRegistry(new JobRegistry([])));
        return builder.Build();
    }
}
