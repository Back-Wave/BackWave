using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BackWave.Core;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Tests.Agents;

/// <summary>
/// A rolling deploy runs nodes of the previous release beside this one. Such a node starts a run without its summary
/// row and deletes a run's workflows without deleting the row; the hourly cleanup puts the runs list right.
/// </summary>
public sealed class AgentRunSummaryReconcileTests
{
    private static void AllowAll(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
    }

    private static async Task<IReadOnlyList<AgentRunSummary>> ListAllAsync(AgentTestHost host)
        => (await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = 200 })).Runs;

    private static async Task<IReadOnlyList<RunSummaryRow>> StoredRowsAsync(AgentTestHost host)
        => await host.Harness.Store.ListRunSummariesAsync(new RunSummaryQuery { Limit = host.Harness.Store.Bounds.MaxMonitorPageSize });

    /// <summary>
    /// Starts the cleanup, which makes its first pass at once and its next an hour later, waits up to 30 seconds for
    /// <paramref name="done"/>, so only the first pass can make it hold, and stops the cleanup.
    /// </summary>
    private static async Task RunOneCleanupPassAsync(AgentTestHost host, Func<Task<bool>> done, string failure)
    {
        var cleanup = new AgentCleanup(host.Harness.Store, null, host.Harness.Client.Clock, NullLogger<AgentCleanup>.Instance);
        await cleanup.StartAsync(CancellationToken.None);
        try
        {
            var waited = Stopwatch.StartNew();
            while (!await done())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), failure);
                await Task.Delay(10);
            }
        }
        finally
        {
            await cleanup.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARunAPreviousReleaseNodeStarted_ListsAfterOneCleanupAndOneRefresherPass()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var previousRelease = new BackWaveClient(PreviousReleaseStore.Wrap(host.Harness.Store), host.Registry, host.Harness.Client.Clock).Agents(host.Services);
        var runId = await previousRelease.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        await host.RefreshAsync();
        Assert.DoesNotContain(runId, (await ListAllAsync(host)).Select(run => run.RunId));

        await RunOneCleanupPassAsync(
            host, async () => (await StoredRowsAsync(host)).Any(row => row.Summary.RunId == runId), "The cleanup did not add a row for the run.");
        await host.RefreshAsync();

        var live = (await host.Agents.GetRunAsync(runId))!;
        var row = Assert.Single(await ListAllAsync(host));
        Assert.Equal(
            (runId, "route", AgentRunStatus.Completed, live.StartedAt, live.EndedAt, 2, host.Harness.Now),
            (row.RunId, row.Agent, row.Status, row.StartedAt, row.EndedAt, row.NodeExecutions, row.RefreshedAt));
    }

    [Fact]
    public async Task ARowWhoseRunAPreviousReleaseNodePurged_IsGoneAfterOneCleanup()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var runId = await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        await host.DrainAsync();
        await host.RefreshAsync();
        await PurgeAsAPreviousReleaseNodeAsync(host, runId);
        await host.RefreshAsync();
        Assert.Equal([runId], (await ListAllAsync(host)).Select(run => run.RunId));

        await RunOneCleanupPassAsync(host, async () => (await StoredRowsAsync(host)).Count == 0, "The cleanup did not delete the row of the purged run.");

        Assert.Empty(await ListAllAsync(host));
    }

    [Fact]
    public async Task OneCleanup_AddsTheRowsOfMoreRunsThanOnePageHolds()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var store = host.Harness.Store;
        var runs = AgentCleanup.ReconcilePage + 1;
        for (var i = 0; i < runs; i++)
        {
            var runId = Guid.NewGuid();
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                new WorkflowDefinition { WorkflowId = runId, Name = "route", Members = [new NewJob(Guid.NewGuid(), "w", "{}"u8.ToArray(), "q", host.Harness.Now.AddDays(1))] },
                host.Harness.Now, new byte[32], "{}"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
        }

        await RunOneCleanupPassAsync(
            host, async () => await store.CountRunSummariesAsync(new RunSummaryFilter(), runs) == runs, $"One cleanup pass did not add a row for each of {runs} runs.");
    }

    [Fact]
    public async Task AFailedReconcile_IsLoggedAsAWarning_AndTheCleanupKeepsRunning()
    {
        var host = new AgentTestHost(gates: AllowAll);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = StoreSpy.Wrap(host.Harness.Store, method =>
        {
            if (method == nameof(IAgentRunSummaryStore.ReconcileRunSummariesAsync))
            {
                failed.TrySetResult();
                throw new TimeoutException("The database did not answer.");
            }
        });
        var capture = new LogCapture();
        var cleanup = new AgentCleanup(store, null, host.Harness.Client.Clock, new Logger<AgentCleanup>(new CapturingLoggerFactory(capture)));

        await cleanup.StartAsync(CancellationToken.None);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waited = Stopwatch.StartNew();
        while (!capture.Records.Any(record => record.EventId == 3117))
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The cleanup did not log the failed reconcile as event 3117.");
            await Task.Delay(10);
        }

        Assert.False(cleanup.ExecuteTask!.IsCompleted);
        await cleanup.StopAsync(CancellationToken.None);
        Assert.Equal(LogLevel.Warning, Assert.Single(capture.Records, record => record.EventId == 3117).Level);
    }

    /// <summary>
    /// Leaves the row of <paramref name="runId"/> as the retention sweep of the previous release does: the run's
    /// workflows and index rows are gone, and its row holds what the refresher last read. This release's sweep deletes
    /// the row with the workflows, so the row is put back through a start of a workflow with the run's id and no index
    /// row, and that workflow is swept again.
    /// </summary>
    private static async Task PurgeAsAPreviousReleaseNodeAsync(AgentTestHost host, Guid runId)
    {
        var store = host.Harness.Store;
        var row = Assert.Single(await StoredRowsAsync(host), row => row.Summary.RunId == runId);
        var later = host.Harness.Now.AddDays(30);
        Assert.True(await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, later, 100) > 0);
        var holder = new NewJob(Guid.NewGuid(), "w", "{}"u8.ToArray(), "q", later);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Name = "route", Members = [holder] }, later, new byte[32], "{}"u8.ToArray(), [], summary: row.Summary));
        Assert.True(Assert.Single(await store.WriteRunSummariesAsync([new RunSummaryWrite(row.Summary, 1, null, WalkFrom: null)], row.RefreshedAt)));
        Assert.Equal(CancelResult.CancelledImmediately, await store.CancelJobAsync(holder.JobId, "test", later));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, later.AddDays(30), 100));
        Assert.Null(await store.GetWorkflowAsync(runId));
    }

    /// <summary>A store as a node of the previous release writes to it: a run start writes no summary row.</summary>
    public class PreviousReleaseStore : DispatchProxy
    {
        private object _inner = null!;

        public static IAgentStoreSurface Wrap(IJobStore inner)
        {
            var proxy = Create<IAgentStoreSurface, PreviousReleaseStore>();
            ((PreviousReleaseStore)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IRunIndexStore.StartRunAsync))
            {
                args![Array.FindIndex(targetMethod.GetParameters(), parameter => parameter.Name == "summary")] = null;
            }
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException e)
            {
                ExceptionDispatchInfo.Throw(e.InnerException!);
                throw;
            }
        }
    }
}
