using System.Diagnostics;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Jobs;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackWave.Hosting.Tests;

/// <summary>
/// How many jobs one claim of a real Worker Group returns, read off the claim span a tracing user sees.
/// A backlog larger than any batch here is due before the group starts, so its first claim is a full one.
/// </summary>
public class ClaimBatchTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);
    private const int Backlog = 300;

    [Fact]
    public async Task A_group_claim_batch_above_32_claims_that_many_jobs_in_one_call()
    {
        var largest = await LargestClaimAsync(new InMemoryJobStore(), "claim-128", maxClaimBatch: 128, poolSize: 128);

        Assert.Equal(128, largest);
    }

    private static async Task<int> LargestClaimAsync(
        IJobStore store, string group, int maxClaimBatch, int poolSize, CapturingLoggerProvider? logs = null)
    {
        var claims = new List<int>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("messaging.consumer.group.name"), group)
                    && activity.GetTagItem("backwave.claimed_count") is int claimed)
                {
                    lock (claims)
                    {
                        claims.Add(claimed);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var registry = new JobRegistry(
            [JobRegistration.Create<PingJob, CountingHandler>("claim-batch-ping", HostingJsonContext.Default.PingJob)]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddSingleton<HandledCount>();
        builder.Services.AddTransient<IJobHandler<PingJob>, CountingHandler>();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .UseRegistry(registry)
            .AddWorkerGroup(new WorkerGroupOptions
            {
                Name = group,
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = TimeSpan.FromMilliseconds(25),
                LeaseDuration = TimeSpan.FromSeconds(30),
                MaxClaimBatch = maxClaimBatch,
                PoolSize = poolSize,
            }));
        await using var app = builder.Build();

        var client = app.Services.GetRequiredService<BackWaveClient>();
        for (var i = 0; i < Backlog; i++)
        {
            await client.EnqueueAsync(new PingJob($"job-{i}"), dueTime: DateTimeOffset.UtcNow);
        }

        await app.StartAsync();
        var handled = app.Services.GetRequiredService<HandledCount>();
        var deadline = DateTimeOffset.UtcNow + TestTimeout;
        while (handled.Value < Backlog && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        await app.StopAsync();

        Assert.Equal(Backlog, handled.Value);
        lock (claims)
        {
            return claims.Max();
        }
    }

    private sealed class HandledCount
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public void Increment() => Interlocked.Increment(ref _value);
    }

    private sealed class CountingHandler(HandledCount handled) : IJobHandler<PingJob>
    {
        public Task HandleAsync(PingJob job, JobContext context, CancellationToken cancellationToken)
        {
            handled.Increment();
            return Task.CompletedTask;
        }
    }
}
