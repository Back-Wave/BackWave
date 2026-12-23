using System.Collections.Concurrent;
using BackWave.Core;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Hosting.Tests;

public sealed class OutcomeHookLog
{
    public ConcurrentQueue<(string Key, int Attempt)> Calls { get; } = new();

    public TaskCompletionSource HeldAttemptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource ReleaseHeldAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource HeldAttemptEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource SettledHandlerReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task WaitForAsync(string key)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (!Calls.Any(call => call.Key == key) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Contains(Calls, call => call.Key == key);
    }
}

public sealed class OutcomeHookHandler(OutcomeHookLog log) : IJobHandler<OutputJob>
{
    public async Task HandleAsync(OutputJob job, JobContext context, CancellationToken cancellationToken)
    {
        context.OnOutcomeApplied = () =>
        {
            log.Calls.Enqueue((job.Key, context.Attempt));
            if (job.Key == "throwing")
            {
                throw new InvalidOperationException("the callback failed");
            }
        };
        if (job.Key == "held" && context.Attempt == 1)
        {
            log.HeldAttemptStarted.TrySetResult();
            await log.ReleaseHeldAttempt.Task;
            log.HeldAttemptEnded.TrySetResult();
        }
        if (job.Key == "settled")
        {
            log.SettledHandlerReturned.TrySetResult();
        }
        if (job.Key == "oversized")
        {
            context.SetOutput(new OutputPayload(job.Key, new string('x', 4096)), OutputJsonContext.Default.OutputPayload);
            // Stay running until the settled job's outcome is buffered, so both rows flush in one batch with
            // the settled row first. The buffer cannot flush while this handler still runs.
            await log.SettledHandlerReturned.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await Task.Delay(250, cancellationToken);
        }
    }
}

public sealed class OutcomeAppliedHookTests
{
    private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(25);

    [Fact]
    public async Task AnAppliedOutcome_CallsItsCallbackOnce_AndOneThatThrowsLeavesTheGroupRunning()
    {
        var store = new InMemoryJobStore();
        var log = new OutcomeHookLog();
        await using var app = await StartAsync(store, log);
        var client = app.Services.GetRequiredService<BackWaveClient>();

        var throwing = await client.EnqueueAsync(new OutputJob("throwing"), dueTime: DateTimeOffset.UtcNow);
        await log.WaitForAsync("throwing");
        var applied = await client.EnqueueAsync(new OutputJob("applied"), dueTime: DateTimeOffset.UtcNow);
        await log.WaitForAsync("applied");
        await app.StopAsync();

        Assert.Equal([("throwing", 1), ("applied", 1)], log.Calls);
        Assert.Equal(JobState.Succeeded, (await store.GetJobAsync(throwing))!.State);
        Assert.Equal(JobState.Succeeded, (await store.GetJobAsync(applied))!.State);
    }

    [Fact]
    public async Task AFencedOutOutcome_NeverCallsItsCallback()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { FenceOutOutcomes = true };
        var log = new OutcomeHookLog();
        await using var app = await StartAsync(store, log);
        var client = app.Services.GetRequiredService<BackWaveClient>();
        var monitor = app.Services.GetRequiredService<BackWaveMonitor>();

        var fenced = await client.EnqueueAsync(new OutputJob("fenced"), dueTime: DateTimeOffset.UtcNow);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while ((await monitor.GetJobAsync(fenced))?.State != JobState.Succeeded && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        await app.StopAsync();

        Assert.Equal(JobState.Succeeded, (await monitor.GetJobAsync(fenced))!.State);
        Assert.Empty(log.Calls);
    }

    [Fact]
    public async Task AnAttemptWhoseLeaseLapsed_ReportsNothing_AndNeverCallsItsCallback()
    {
        var store = new InMemoryJobStore();
        var log = new OutcomeHookLog();
        await using var app = await StartAsync(store, log, group => group with { LeaseDuration = TimeSpan.FromSeconds(2) });
        var client = app.Services.GetRequiredService<BackWaveClient>();

        var held = await client.EnqueueAsync(new OutputJob("held"), dueTime: DateTimeOffset.UtcNow);
        await log.HeldAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await log.WaitForAsync("held");
        log.ReleaseHeldAttempt.SetResult();
        await log.HeldAttemptEnded.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await client.EnqueueAsync(new OutputJob("after"), dueTime: DateTimeOffset.UtcNow);
        await log.WaitForAsync("after");
        await app.StopAsync();

        Assert.Equal([("held", 2), ("after", 1)], log.Calls);
        var stored = (await store.GetJobAsync(held))!;
        Assert.Equal((JobState.Succeeded, 2), (stored.State, stored.Attempt));
    }

    [Fact]
    public async Task AnOutcomeWriteThatCommitsAndThenThrows_StillCallsItsCallback()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { CommitNextOutcomesThenThrow = true };
        var log = new OutcomeHookLog();
        await using var app = await StartAsync(store, log);
        var client = app.Services.GetRequiredService<BackWaveClient>();

        var committed = await client.EnqueueAsync(new OutputJob("committed"), dueTime: DateTimeOffset.UtcNow);
        await log.WaitForAsync("committed");
        await app.StopAsync();

        Assert.False(store.CommitNextOutcomesThenThrow);
        Assert.Equal([("committed", 1)], log.Calls);
        Assert.Equal(JobState.Succeeded, (await store.GetJobAsync(committed))!.State);
    }

    [Fact]
    public async Task ARowAppliedBeforeTheStoreRejectedItsBatch_CallsItsCallbackAfterTheReApply()
    {
        // A store that applies rows one at a time settles the rows ahead of an over-cap Job Output before it
        // throws. The re-apply gets StaleLease back for those rows, but their outcomes did apply.
        var store = new FaultableStore(new InMemoryJobStore()) { RowOutputCap = 64 };
        var log = new OutcomeHookLog();
        await using var app = await StartAsync(store, log, group => group with
        {
            // No tick may flush the buffer between the two handlers, so the claim comes from a Wake-Up Hint.
            PollInterval = TimeSpan.FromMinutes(10),
            MaintenanceInterval = TimeSpan.FromMinutes(10),
            PoolSize = 2,
        });
        var client = app.Services.GetRequiredService<BackWaveClient>();

        var settled = await client.EnqueueAsync(new OutputJob("settled"), dueTime: DateTimeOffset.UtcNow);
        var oversized = await client.EnqueueAsync(new OutputJob("oversized"), dueTime: DateTimeOffset.UtcNow);
        await store.WakeAsync("default");
        await log.WaitForAsync("oversized");
        await app.StopAsync();

        Assert.Equal((1, 2), (store.RowsSettledBeforeRejection, store.ReportOutcomesCalls));
        Assert.Equal([("oversized", 1), ("settled", 1)], log.Calls.Order());
        Assert.Equal(JobState.Succeeded, (await store.GetJobAsync(settled))!.State);
        Assert.Equal(JobState.DeadLettered, (await store.GetJobAsync(oversized))!.State);
    }

    private static async Task<WebApplication> StartAsync(
        IJobStore store, OutcomeHookLog log, Func<WorkerGroupOptions, WorkerGroupOptions>? shape = null)
    {
        var registry = new JobRegistry(
        [
            JobRegistration.Create<OutputJob, OutcomeHookHandler>("outcome-hook", OutputJsonContext.Default.OutputJob, "default"),
        ]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(log);
        builder.Services.AddTransient<IJobHandler<OutputJob>, OutcomeHookHandler>();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .UseRegistry(registry)
            .AddWorkerGroup((shape ?? (group => group))(new WorkerGroupOptions
            {
                Name = "workers",
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = FastPoll,
                MaintenanceInterval = FastPoll,
                LeaseDuration = TimeSpan.FromSeconds(30),
                HeartbeatInterval = TimeSpan.FromMinutes(10),
                RetryPolicy = new RetryPolicy { MaxAttempts = 5, Backoff = _ => TimeSpan.Zero },
            })));
        var app = builder.Build();
        await app.StartAsync();
        return app;
    }
}
