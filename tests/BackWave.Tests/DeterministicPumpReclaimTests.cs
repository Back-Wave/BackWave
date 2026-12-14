using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using BackWave.Diagnostics;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests;

public sealed record ImportLedger(string Name);

public sealed class ImportLedgerHandler(AttemptGates gates) : IJobHandler<ImportLedger>
{
    public async Task HandleAsync(ImportLedger job, JobContext context, CancellationToken cancellationToken)
    {
        gates.Started.Add(context.Attempt);
        await gates.For(context.Attempt).Task.WaitAsync(cancellationToken);
    }
}

public sealed class AttemptGates
{
    private readonly Dictionary<int, TaskCompletionSource> _gates = [];

    public List<int> Started { get; } = [];

    public TaskCompletionSource For(int attempt)
        => _gates.TryGetValue(attempt, out var gate) ? gate : _gates[attempt] = new TaskCompletionSource();
}

[JsonSerializable(typeof(ImportLedger))]
internal sealed partial class PumpJsonContext : JsonSerializerContext;

// A node that pauses inside an Attempt past its Lease, then resumes, can claim the next Attempt of the same
// job while the paused one still runs. The Worker Group keeps one execution per job, the latest claim, and
// the earlier Attempt reports nothing when it ends. The pump must do the same.
public sealed class DeterministicPumpReclaimTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // A lapse after attempt 1 is due at once, so the sweep's own claim takes attempt 2; a lapse after
    // attempt 2 waits ten minutes, so nothing re-claims the job before the heartbeat that finds it lost.
    private static readonly RetryPolicy Retry = new()
    {
        MaxAttempts = 5,
        Backoff = failedAttempt => failedAttempt == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(10),
    };

    private readonly InMemoryJobStore _store = new();
    private readonly AttemptGates _gates = new();
    private readonly BackWaveClient _client;
    private readonly DeterministicPump _pump;
    private Guid _jobId;

    public DeterministicPumpReclaimTests()
    {
        var services = new ServiceCollection()
            .AddSingleton(_gates)
            .AddTransient<IJobHandler<ImportLedger>, ImportLedgerHandler>()
            .BuildServiceProvider();
        var registry = new JobRegistry(
        [
            JobRegistration.Create<ImportLedger, ImportLedgerHandler>(
                "import-ledger", PumpJsonContext.Default.ImportLedger),
        ]);
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = "node-a",
            Policy = new DispatchPolicy.Strict(["default"]),
            LeaseDuration = Lease,
            RetryPolicy = Retry,
        });
        _client = new BackWaveClient(_store, registry);
        _pump = new DeterministicPump(driver, _store, registry, services);
    }

    // Without a SynchronizationContext a released gate finishes its handler inline, so the next pump call
    // sees the execution complete. Under xUnit's context the ending is posted and can miss it. The body
    // starts with no context, so every await in it resumes without one, and the test thread gets its
    // context back before this returns.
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

    // Attempt 1 starts, the node stops heartbeating past the Lease, and its own sweep reclaims the job and
    // claims attempt 2 while attempt 1 still runs.
    private async Task ReclaimWhileAttemptOneRunsAsync()
    {
        _jobId = await _client.EnqueueAsync(new ImportLedger("q4"), dueTime: T0);
        await _pump.PumpAsync(T0);
        await _pump.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(1));
        Assert.Equal([1, 2], _gates.Started);
    }

    [Fact]
    public Task AHeartbeatThatFindsAReclaimedJobsLeaseLost_AbandonsItWithoutThrowing() => WithoutSynchronizationContext(async () =>
    {
        await ReclaimWhileAttemptOneRunsAsync();

        // The node pauses again past attempt 2's Lease; the sweep lapses it, and the heartbeat finds it lost.
        var lapsed = T0 + (2 * Lease) + TimeSpan.FromSeconds(2);
        await _pump.PumpAsync(lapsed);
        await _pump.HeartbeatAsync(lapsed);

        Assert.False(_pump.HasWorkInFlight);
        _gates.For(1).SetResult();
        _gates.For(2).SetResult();
        _gates.For(3).SetResult();
        await _pump.PumpAsync(lapsed + TimeSpan.FromMinutes(10));
        Assert.Equal([1, 2, 3], _gates.Started);
        var job = await _store.GetJobAsync(_jobId);
        Assert.Equal((JobState.Succeeded, 3), (job!.State, job.Attempt));
    });

    [Fact]
    public Task AnEarlierAttemptThatEndsAfterItsJobWasReclaimed_LeavesTheLatestAttemptRunningOnItsLease() => WithoutSynchronizationContext(async () =>
    {
        await ReclaimWhileAttemptOneRunsAsync();

        _gates.For(1).SetResult();
        await _pump.PumpAsync(T0 + Lease + TimeSpan.FromSeconds(2));
        Assert.True(_pump.HasWorkInFlight);

        // Attempt 2 heartbeats on, so its Lease outlives the window it was claimed with.
        await _pump.HeartbeatAsync(T0 + Lease + TimeSpan.FromSeconds(30));
        await _pump.PumpAsync(T0 + (2 * Lease) + TimeSpan.FromSeconds(10));

        _gates.For(2).SetResult();
        await _pump.PumpAsync(T0 + (2 * Lease) + TimeSpan.FromSeconds(11));
        Assert.Equal([1, 2], _gates.Started);
        var job = await _store.GetJobAsync(_jobId);
        Assert.Equal((JobState.Succeeded, 2), (job!.State, job.Attempt));
    });

    [Fact]
    public Task AnAttemptReplacedByAReclaim_KeepsItsSpanOpenUntilItEnds() => WithoutSynchronizationContext(async () =>
    {
        var stopped = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);
        Activity? AttemptOneSpan() => stopped.SingleOrDefault(a =>
            a.GetTagItem("messaging.message.id") as string == _jobId.ToString()
            && a.GetTagItem("backwave.attempt") is 1);

        await ReclaimWhileAttemptOneRunsAsync();
        Assert.Null(AttemptOneSpan());

        _gates.For(1).SetResult();
        var span = AttemptOneSpan();
        Assert.NotNull(span);
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.Contains(span.Events, e => e.Name == "lease-lost");
    });
}
