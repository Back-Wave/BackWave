using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using BackWave.Diagnostics;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests;

public class DeterministicPumpTelemetryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UnwrittenOutcomes_CountTheOutcomeUntilItsWriteAnswers()
    {
        var group = $"harness-{Guid.NewGuid():N}";
        var deltas = new ConcurrentQueue<long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == BackWaveDiagnostics.SourceName
                    && instrument.Name == "backwave.worker.outcomes.unwritten")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "messaging.consumer.group.name" && tag.Value as string == group)
                {
                    deltas.Enqueue(value);
                }
            }
        });
        listener.Start();

        var services = new ServiceCollection()
            .AddSingleton<ExecutionRecorder>()
            .AddTransient<IJobHandler<SendWelcomeEmail>, SendWelcomeEmailHandler>()
            .BuildServiceProvider();
        var registry = Generated.BackWaveJobs.CreateRegistry();
        var store = new InMemoryJobStore();
        var driver = new NodeDriver(new NodeOptions { WorkerId = "node-1", Policy = new Core.DispatchPolicy.Strict(["default"]) });
        var pump = new DeterministicPump(driver, store, registry, services, consumerGroup: group);
        await new BackWaveClient(store, registry).EnqueueAsync(new SendWelcomeEmail("ada@example.test"), dueTime: T0);

        await pump.PumpAsync(T0);

        Assert.Equal([1L, -1L], deltas);
    }

    [Fact]
    public async Task AFaultedOutcomeWrite_StillStopsTheProcessSpan()
    {
        var spans = new ConcurrentBag<Activity>();
        using var listener = ListenForStoppedSpans(spans);
        var store = new OutcomeAnsweringStore(new InMemoryJobStore(), _ => throw new InvalidOperationException("store down"));
        var (pump, jobId) = await EnqueueOneJobAsync(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => pump.PumpAsync(T0));

        Assert.Single(spans, span => IsProcessSpanOf(span, jobId));
    }

    [Fact]
    public async Task AShortOutcomeAnswer_HaltsWithOutcomeBatchCountMismatch_AndStopsTheProcessSpan()
    {
        var spans = new ConcurrentBag<Activity>();
        using var listener = ListenForStoppedSpans(spans);
        var store = new OutcomeAnsweringStore(new InMemoryJobStore(), _ => []);
        var (pump, jobId) = await EnqueueOneJobAsync(store);

        var halt = await Assert.ThrowsAsync<InvariantViolationException>(() => pump.PumpAsync(T0));

        Assert.Equal(InvariantTrigger.OutcomeBatchCountMismatch, halt.Trigger);
        Assert.Single(spans, span => IsProcessSpanOf(span, jobId));
    }

    [Fact]
    public async Task AFailureTheStoreFencedOut_SettlesFencedOut_WithNoRetryOrDeadLetter()
    {
        var spans = new ConcurrentBag<Activity>();
        using var listener = ListenForStoppedSpans(spans);
        var store = new OutcomeAnsweringStore(
            new InMemoryJobStore(),
            batch => [.. batch.Select(row => new OutcomeReportResult(row.JobId, OutcomeResult.StaleLease))]);
        var services = new ServiceCollection()
            .AddSingleton<AttemptRecorder>()
            .AddTransient<IJobHandler<ChargeCard>, ChargeCardHandler>()
            .BuildServiceProvider();
        var registry = new JobRegistry(
        [
            JobRegistration.Create<ChargeCard, ChargeCardHandler>("charge-card", FailureJsonContext.Default.ChargeCard),
        ]);
        var driver = new NodeDriver(new NodeOptions { WorkerId = "node-1", Policy = new Core.DispatchPolicy.Strict(["default"]) });
        var pump = new DeterministicPump(driver, store, registry, services);
        var jobId = await new BackWaveClient(store, registry).EnqueueAsync(new ChargeCard("order-1"), dueTime: T0);

        await pump.PumpAsync(T0);

        var process = Assert.Single(spans, span => IsProcessSpanOf(span, jobId));
        Assert.DoesNotContain(process.Events, e => e.Name is "retry-scheduled" or "dead-lettered" or "cancelled");
        Assert.Contains(process.Events, e => e.Name == "fenced-out");
    }

    private static async Task<(DeterministicPump Pump, Guid JobId)> EnqueueOneJobAsync(IJobStore store)
    {
        var services = new ServiceCollection()
            .AddSingleton<ExecutionRecorder>()
            .AddTransient<IJobHandler<SendWelcomeEmail>, SendWelcomeEmailHandler>()
            .BuildServiceProvider();
        var registry = Generated.BackWaveJobs.CreateRegistry();
        var driver = new NodeDriver(new NodeOptions { WorkerId = "node-1", Policy = new Core.DispatchPolicy.Strict(["default"]) });
        var pump = new DeterministicPump(driver, store, registry, services);
        var jobId = await new BackWaveClient(store, registry).EnqueueAsync(new SendWelcomeEmail("ada@example.test"), dueTime: T0);
        return (pump, jobId);
    }

    private static ActivityListener ListenForStoppedSpans(ConcurrentBag<Activity> spans)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static bool IsProcessSpanOf(Activity span, Guid jobId)
        => span.OperationName == "process" && Equals(span.GetTagItem("messaging.message.id"), jobId.ToString());

    /// <summary>Answers every outcome batch from <paramref name="answer"/> instead of the inner store.</summary>
    private sealed class OutcomeAnsweringStore(
        InMemoryJobStore memory, Func<IReadOnlyList<OutcomeReport>, IReadOnlyList<OutcomeReportResult>> answer)
        : DelegatingJobStore(memory), IJobStore
    {
        public new ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
            IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(answer(batch));
    }
}
