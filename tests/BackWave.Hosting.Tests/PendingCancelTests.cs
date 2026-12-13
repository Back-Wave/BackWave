using System.Collections.Concurrent;
using BackWave.Core;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Operations;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Hosting.Tests;

/// <summary>
/// An operator cancel of a running job is final: when the lease ends before a heartbeat delivers the
/// request, by a clean stop or by a failed attempt, the job ends Cancelled and no node starts it again.
/// </summary>
public class PendingCancelTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private static readonly JobRegistry Registry = new(
    [
        JobRegistration.Create<PingJob, CancelProbeHandler>("ping", HostingJsonContext.Default.PingJob),
    ]);

    private static WebApplication BuildHost(IJobStore store, CancelProbe probe, string workerName)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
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
                // No heartbeat lands inside the test, so the request is still pending when the lease ends.
                LeaseDuration = TimeSpan.FromMinutes(5),
                HeartbeatInterval = TimeSpan.FromMinutes(4),
                RetryPolicy = new RetryPolicy { MaxAttempts = 3, Backoff = _ => TimeSpan.Zero },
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
/// "block" waits for its token, "fail" throws once the test releases it, "sentinel" succeeds at once.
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
        }
    }
}
