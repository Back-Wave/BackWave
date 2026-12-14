using System.Collections.Concurrent;
using System.Diagnostics;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Operations;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackWave.Hosting.Tests;

/// <summary>
/// An operator cancel of a running job is final: when the lease ends before a heartbeat delivers the
/// request, by a clean stop or by a failed attempt, the job ends Cancelled and no node starts it again. An
/// attempt that succeeds first ends the job Succeeded with no cancel pending.
/// </summary>
public class PendingCancelTests
{
    private const int RetryScheduledEventId = 1201;
    private const int DeadLetteredEventId = 1203;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private static readonly JobRegistry Registry = new(
    [
        JobRegistration.Create<PingJob, CancelProbeHandler>("ping", HostingJsonContext.Default.PingJob),
    ]);

    private static WebApplication BuildHost(
        IJobStore store,
        CancelProbe probe,
        string workerName,
        int maxAttempts = 3,
        ILoggerProvider? logs = null,
        TimeSpan? heartbeatInterval = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddSingleton(probe);
        builder.Services.AddTransient<IJobHandler<PingJob>, CancelProbeHandler>();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .UseRegistry(Registry)
            .AddWorkerGroup(new WorkerGroupOptions
            {
                Name = workerName,
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = TimeSpan.FromMilliseconds(25),
                // By default no heartbeat lands inside the test, so the request is still pending when the lease ends.
                LeaseDuration = TimeSpan.FromMinutes(5),
                HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromMinutes(4),
                RetryPolicy = new RetryPolicy { MaxAttempts = maxAttempts, Backoff = _ => TimeSpan.Zero },
            }));
        return builder.Build();
    }

    [Fact]
    public async Task ACleanStop_OfANodeRunningACancelledJob_EndsItCancelled_AndNoNodeStartsItAgain()
    {
        var store = new InMemoryJobStore();
        var probe = new CancelProbe();
        await using var nodeA = BuildHost(store, probe, "node-a");
        await nodeA.StartAsync();
        var client = nodeA.Services.GetRequiredService<BackWaveClient>();
        var monitor = nodeA.Services.GetRequiredService<BackWaveMonitor>();

        var jobId = await client.EnqueueAsync(new PingJob("block"), dueTime: DateTimeOffset.UtcNow);
        await probe.Started.Task.WaitAsync(TestTimeout);
        var cancel = await nodeA.Services.GetRequiredService<BackWaveOperator>().CancelJobAsync(jobId, "operator");
        Assert.Equal(CancelResult.CancellationRequested, cancel);

        await nodeA.StopAsync();

        await using var nodeB = BuildHost(store, probe, "node-b");
        await nodeB.StartAsync();
        await RunSentinelThroughAsync(client, monitor);
        await nodeB.StopAsync();

        Assert.Equal([1], probe.AttemptsOf("block"));
        var job = await monitor.GetJobAsync(jobId);
        Assert.Equal(JobState.Cancelled, job!.State);
        Assert.False(job.CancelRequested);
        Assert.Equal(JobState.Cancelled, (await monitor.GetJobHistoryAsync(jobId))[^1].State);
    }

    [Fact]
    public async Task AFailedAttempt_OfACancelledJob_EndsItCancelled_InsteadOfRetrying()
    {
        var store = new InMemoryJobStore();
        var probe = new CancelProbe();
        await using var node = BuildHost(store, probe, "node-a");
        await node.StartAsync();
        var client = node.Services.GetRequiredService<BackWaveClient>();
        var monitor = node.Services.GetRequiredService<BackWaveMonitor>();

        var jobId = await client.EnqueueAsync(new PingJob("fail"), dueTime: DateTimeOffset.UtcNow);
        await probe.Started.Task.WaitAsync(TestTimeout);
        var cancel = await node.Services.GetRequiredService<BackWaveOperator>().CancelJobAsync(jobId, "operator");
        Assert.Equal(CancelResult.CancellationRequested, cancel);

        // The handler throws after the request landed and before any heartbeat delivered it.
        probe.Fail.SetResult();
        await WaitUntilAsync(async () => (await monitor.GetJobAsync(jobId))!.State != JobState.Leased);
        await RunSentinelThroughAsync(client, monitor);
        await node.StopAsync();

        Assert.Equal([1], probe.AttemptsOf("fail"));
        var job = await monitor.GetJobAsync(jobId);
        Assert.Equal(JobState.Cancelled, job!.State);
        Assert.False(job.CancelRequested);
        Assert.Equal(JobState.Cancelled, (await monitor.GetJobHistoryAsync(jobId))[^1].State);
    }

    [Theory]
    [InlineData(3)] // the Core asks for a retry
    [InlineData(1)] // the Core asks for a dead-letter
    public async Task AFailedAttempt_OfACancelledJob_LogsAndCountsNoRetryOrDeadLetter(int maxAttempts)
    {
        using var metrics = new MeterCapture("ping");
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(listener);
        var logs = new CapturingLoggerProvider();
        var store = new InMemoryJobStore();
        var probe = new CancelProbe();
        await using var node = BuildHost(store, probe, "node-a", maxAttempts, logs);
        await node.StartAsync();
        var client = node.Services.GetRequiredService<BackWaveClient>();
        var monitor = node.Services.GetRequiredService<BackWaveMonitor>();

        var jobId = await client.EnqueueAsync(new PingJob("fail"), dueTime: DateTimeOffset.UtcNow);
        await probe.Started.Task.WaitAsync(TestTimeout);
        await node.Services.GetRequiredService<BackWaveOperator>().CancelJobAsync(jobId, "operator");
        probe.Fail.SetResult();
        await WaitUntilAsync(async () => (await monitor.GetJobAsync(jobId))!.State != JobState.Leased);
        await RunSentinelThroughAsync(client, monitor);
        await node.StopAsync();

        Assert.Equal(JobState.Cancelled, (await monitor.GetJobAsync(jobId))!.State);
        Assert.DoesNotContain(logs.Entries, entry => entry.EventId is RetryScheduledEventId or DeadLetteredEventId);
        Assert.Equal(0, metrics.Sum("backwave.jobs.dead_lettered"));
        // The handler did throw, so its Attempt counts as failed whatever the store made of the job.
        Assert.Equal(1, metrics.Sum("backwave.jobs.failed"));
        var process = Assert.Single(spans, span =>
            span.OperationName == "process" && Equals(span.GetTagItem("messaging.message.id"), jobId.ToString()));
        Assert.DoesNotContain(process.Events, e => e.Name is "retry-scheduled" or "dead-lettered");
        Assert.Contains(process.Events, e => e.Name == "cancelled");
    }

    [Theory]
    [InlineData("fail", 3)] // the Core asks for a retry
    [InlineData("fail", 1)] // the Core asks for a dead-letter
    [InlineData("block", 3)] // a heartbeat delivers the cancel and the handler honors it
    public async Task AnOutcomeTheStoreFencedOut_SettlesFencedOut_WithNoDisposition(string job, int maxAttempts)
    {
        using var metrics = new MeterCapture("ping");
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(listener);
        var logs = new CapturingLoggerProvider();
        // The inner store applies each outcome, but the answer says the fence refused it.
        var store = new FaultableStore(new InMemoryJobStore()) { FenceOutOutcomes = true };
        var probe = new CancelProbe();
        var heartbeat = job == "block" ? TimeSpan.FromMilliseconds(50) : (TimeSpan?)null;
        await using var node = BuildHost(store, probe, "node-a", maxAttempts, logs, heartbeat);
        await node.StartAsync();
        var client = node.Services.GetRequiredService<BackWaveClient>();
        var monitor = node.Services.GetRequiredService<BackWaveMonitor>();

        var jobId = await client.EnqueueAsync(new PingJob(job), dueTime: DateTimeOffset.UtcNow);
        await probe.Started.Task.WaitAsync(TestTimeout);
        await node.Services.GetRequiredService<BackWaveOperator>().CancelJobAsync(jobId, "operator");
        probe.Fail.SetResult();
        await WaitUntilAsync(async () => (await monitor.GetJobAsync(jobId))!.State != JobState.Leased);
        await RunSentinelThroughAsync(client, monitor);
        await node.StopAsync();

        Assert.DoesNotContain(logs.Entries, entry => entry.EventId is RetryScheduledEventId or DeadLetteredEventId);
        Assert.Equal(0, metrics.Sum("backwave.jobs.dead_lettered"));
        var process = Assert.Single(spans, span =>
            span.OperationName == "process" && Equals(span.GetTagItem("messaging.message.id"), jobId.ToString()));
        Assert.DoesNotContain(process.Events, e => e.Name is "retry-scheduled" or "dead-lettered" or "cancelled");
        Assert.Contains(process.Events, e => e.Name == "fenced-out");
    }

    [Fact]
    public async Task ASucceededAttempt_OfACancelledJob_EndsSucceeded_WithNoCancelPending()
    {
        var store = new InMemoryJobStore();
        var probe = new CancelProbe();
        await using var node = BuildHost(store, probe, "node-a");
        await node.StartAsync();
        var client = node.Services.GetRequiredService<BackWaveClient>();
        var monitor = node.Services.GetRequiredService<BackWaveMonitor>();

        var jobId = await client.EnqueueAsync(new PingJob("succeed"), dueTime: DateTimeOffset.UtcNow);
        await probe.Started.Task.WaitAsync(TestTimeout);
        var cancel = await node.Services.GetRequiredService<BackWaveOperator>().CancelJobAsync(jobId, "operator");
        Assert.Equal(CancelResult.CancellationRequested, cancel);

        // The handler returns after the request landed and before any heartbeat delivered it.
        probe.Succeed.SetResult();
        await WaitUntilAsync(async () => (await monitor.GetJobAsync(jobId))!.State != JobState.Leased);
        await node.StopAsync();

        var job = await monitor.GetJobAsync(jobId);
        Assert.Equal(JobState.Succeeded, job!.State);
        Assert.False(job.CancelRequested);
    }

    // A job enqueued now runs only after every job due before it was claimed, so once it succeeds a
    // node has had its chance at anything a cancel left claimable.
    private static async Task RunSentinelThroughAsync(BackWaveClient client, BackWaveMonitor monitor)
    {
        var sentinel = await client.EnqueueAsync(new PingJob("sentinel"), dueTime: DateTimeOffset.UtcNow);
        await WaitUntilAsync(async () => (await monitor.GetJobAsync(sentinel))!.State == JobState.Succeeded);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}

/// <summary>Records every Attempt it starts, by job name.</summary>
public sealed class CancelProbe
{
    private readonly ConcurrentQueue<(string Name, int Attempt)> _starts = new();

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Succeed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Record(string name, int attempt)
    {
        _starts.Enqueue((name, attempt));
        if (name != "sentinel")
        {
            Started.TrySetResult();
        }
    }

    public int[] AttemptsOf(string name) => [.. _starts.Where(start => start.Name == name).Select(start => start.Attempt)];
}

/// <summary>
/// "block" waits for its token, "fail" throws once the test releases it, "succeed" returns once the test
/// releases it, "sentinel" succeeds at once.
/// </summary>
public sealed class CancelProbeHandler(CancelProbe probe) : IJobHandler<PingJob>
{
    public async Task HandleAsync(PingJob job, JobContext context, CancellationToken cancellationToken)
    {
        probe.Record(job.Name, context.Attempt);
        switch (job.Name)
        {
            case "block":
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                break;
            case "fail":
                await probe.Fail.Task.WaitAsync(cancellationToken);
                throw new InvalidOperationException("the handler failed after the cancel request");
            case "succeed":
                await probe.Succeed.Task.WaitAsync(cancellationToken);
                break;
        }
    }
}
