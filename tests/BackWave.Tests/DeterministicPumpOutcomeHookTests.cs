using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests;

public sealed record HookedImport(string Name);

public sealed class AppliedAttempts
{
    public List<(string Name, int Attempt)> Calls { get; } = [];
}

public sealed class HookedImportHandler(AttemptGates gates, AppliedAttempts applied) : IJobHandler<HookedImport>
{
    public async Task HandleAsync(HookedImport job, JobContext context, CancellationToken cancellationToken)
    {
        context.OnOutcomeApplied = () =>
        {
            applied.Calls.Add((job.Name, context.Attempt));
            if (job.Name == "throwing")
            {
                throw new InvalidOperationException("the callback failed");
            }
        };
        gates.Started.Add(context.Attempt);
        await gates.For(context.Attempt).Task.WaitAsync(cancellationToken);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(HookedImport))]
internal sealed partial class HookedImportJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

public sealed class DeterministicPumpOutcomeHookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private readonly InMemoryJobStore _store = new();
    private readonly AttemptGates _gates = new();
    private readonly AppliedAttempts _applied = new();
    private readonly ServiceProvider _services;
    private readonly JobRegistry _registry;
    private readonly BackWaveClient _client;

    public DeterministicPumpOutcomeHookTests()
    {
        _services = new ServiceCollection()
            .AddSingleton(_gates)
            .AddSingleton(_applied)
            .AddTransient<IJobHandler<HookedImport>, HookedImportHandler>()
            .BuildServiceProvider();
        _registry = new JobRegistry(
        [
            JobRegistration.Create<HookedImport, HookedImportHandler>("hooked-import", HookedImportJsonContext.Default.HookedImport),
        ]);
        _client = new BackWaveClient(_store, _registry);
    }

    private DeterministicPump Pump(string workerId, IJobStore? store = null) => new(
        new NodeDriver(new NodeOptions
        {
            WorkerId = workerId,
            Policy = new DispatchPolicy.Strict(["default"]),
            LeaseDuration = Lease,
            RetryPolicy = new RetryPolicy { MaxAttempts = 5, Backoff = _ => TimeSpan.Zero },
        }),
        store ?? _store, _registry, _services);

    // With no SynchronizationContext a released gate ends its handler inline, so the next pump call sees the
    // execution complete.
    private static Task WithoutSynchronizationContext(Func<Task> body)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return body();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public Task AnAppliedOutcome_CallsItsCallbackOnce_AndOneThatThrowsChangesNothing() => WithoutSynchronizationContext(async () =>
    {
        var pump = Pump("node-a");
        _gates.For(1).SetResult();
        var throwing = await _client.EnqueueAsync(new HookedImport("throwing"), dueTime: T0);
        var applied = await _client.EnqueueAsync(new HookedImport("applied"), dueTime: T0);

        await pump.PumpAsync(T0);
        await pump.PumpAsync(T0 + TimeSpan.FromSeconds(1));

        Assert.Equal([("applied", 1), ("throwing", 1)], _applied.Calls.Order());
        Assert.Equal(JobState.Succeeded, (await _store.GetJobAsync(throwing))!.State);
        Assert.Equal(JobState.Succeeded, (await _store.GetJobAsync(applied))!.State);
    });

    [Fact]
    public Task AnOutcomeWriteThatCommitsAndThenThrows_StillCallsItsCallback() => WithoutSynchronizationContext(async () =>
    {
        var pump = Pump("node-a", new CommitsThenThrows(_store));
        _gates.For(1).SetResult();
        var job = await _client.EnqueueAsync(new HookedImport("committed"), dueTime: T0);

        await Assert.ThrowsAsync<TimeoutException>(async () => await pump.PumpAsync(T0));

        Assert.Equal([("committed", 1)], _applied.Calls);
        Assert.Equal(JobState.Succeeded, (await _store.GetJobAsync(job))!.State);
    });

    private sealed class CommitsThenThrows(IJobStore inner) : DelegatingJobStore(inner), IJobStore
    {
        public new async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
            IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            await base.ReportOutcomesAsync(batch, now, cancellationToken);
            throw new TimeoutException("The connection dropped after the outcome write committed.");
        }
    }

    [Fact]
    public Task AnAttemptWhoseJobWasReclaimed_ReportsNothing_AndNeverCallsItsCallback() => WithoutSynchronizationContext(async () =>
    {
        var pump = Pump("node-a");
        var job = await _client.EnqueueAsync(new HookedImport("reclaimed"), dueTime: T0);
        await pump.PumpAsync(T0);
        await pump.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(1));
        Assert.Equal([1, 2], _gates.Started);

        _gates.For(1).SetResult();
        await pump.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(2));
        _gates.For(2).SetResult();
        await pump.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(3));

        Assert.Equal([("reclaimed", 2)], _applied.Calls);
        var stored = (await _store.GetJobAsync(job))!;
        Assert.Equal((JobState.Succeeded, 2), (stored.State, stored.Attempt));
    });

    [Fact]
    public Task AnOutcomeTheStoreFencesOut_NeverCallsItsCallback() => WithoutSynchronizationContext(async () =>
    {
        var first = Pump("node-a");
        var second = Pump("node-b");
        var job = await _client.EnqueueAsync(new HookedImport("fenced"), dueTime: T0);
        await first.PumpAsync(T0);
        _gates.For(2).SetResult();
        await second.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(1));
        Assert.Equal([1, 2], _gates.Started);

        _gates.For(1).SetResult();
        await first.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(2));

        Assert.Equal([("fenced", 2)], _applied.Calls);
        var stored = (await _store.GetJobAsync(job))!;
        Assert.Equal((JobState.Succeeded, 2), (stored.State, stored.Attempt));
    });
}
