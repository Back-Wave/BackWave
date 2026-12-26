using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace BackWave.Hosting.Tests;

public class PurgeWalkGaugeTests
{
    private const string Gauge = "backwave.retention.purge_walk.since_wrap";
    private static readonly DateTimeOffset Start = new(2031, 3, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    [Fact]
    public async Task The_gauge_reports_the_seconds_since_the_wrap_and_grows_while_no_purge_call_runs()
    {
        var store = new InMemoryJobStore();
        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, Start - Keep - TimeSpan.FromMinutes(10), 32);
        var clock = new FakeTimeProvider(Start);
        var measurements = new ConcurrentBag<(double Value, string? StateClass)>();
        using var listener = Listen(measurements);
        using var service = new BackWaveMetricsService(store, new PurgeRetention(Keep, null), clock);

        await service.StartAsync(CancellationToken.None);
        await WaitForMeasurementAsync(listener, measurements, 600);
        clock.Advance(TimeSpan.FromMinutes(5));
        await WaitForMeasurementAsync(listener, measurements, 900);
        await service.StopAsync(CancellationToken.None);

        Assert.All(measurements.Where(m => m.Value is 600 or 900), m => Assert.Equal("SucceededOrCancelled", m.StateClass));
    }

    [Fact]
    public void AddBackWave_measures_against_the_shortest_retention_of_its_worker_groups()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(new InMemoryJobStore())
            .UseRegistry(new JobRegistry([]))
            .AddWorkerGroup(new WorkerGroupOptions { Name = "a", Policy = new DispatchPolicy.Strict("a"), Retention = new RetentionPolicy { KeepSucceeded = TimeSpan.FromHours(3) } })
            .AddWorkerGroup(new WorkerGroupOptions { Name = "b", Policy = new DispatchPolicy.Strict("b"), Retention = new RetentionPolicy { KeepDeadLettered = TimeSpan.FromDays(2) } })
            .AddWorkerGroup(new WorkerGroupOptions { Name = "c", Policy = new DispatchPolicy.Strict("c"), Retention = null }));
        using var host = builder.Build();

        Assert.Equal(
            new PurgeRetention(TimeSpan.FromHours(3), TimeSpan.FromDays(2)),
            host.Services.GetRequiredService<PurgeRetention>());
    }

    private static MeterListener Listen(ConcurrentBag<(double Value, string? StateClass)> measurements)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == BackWaveDiagnostics.SourceName && instrument.Name == Gauge)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            measurements.Add((value, tags.ToArray().SingleOrDefault(t => t.Key == "backwave.retention.class").Value as string)));
        listener.Start();
        return listener;
    }

    private static async Task WaitForMeasurementAsync(MeterListener listener, ConcurrentBag<(double Value, string? StateClass)> measurements, double seconds)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            listener.RecordObservableInstruments();
            if (measurements.Any(m => m.Value == seconds))
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, $"the gauge never reported {seconds} s: [{string.Join(", ", measurements.Select(m => m.Value).Distinct())}]");
            await Task.Delay(20);
        }
    }
}
