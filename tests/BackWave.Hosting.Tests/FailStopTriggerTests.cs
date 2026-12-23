using System.Net;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace BackWave.Hosting.Tests;

/// <summary>A job whose handler parks until the test releases it, so a heartbeat can fire mid-execution.</summary>
public sealed record ParkedJob(string Name);

/// <summary>The latch a <see cref="ParkedJob"/> handler waits on, so one test owns exactly one gate.</summary>
public sealed class ExecutionGate
{
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ParkedHandler(ExecutionGate gate) : IJobHandler<ParkedJob>
{
    public async Task HandleAsync(ParkedJob job, JobContext context, CancellationToken cancellationToken)
    {
        gate.Entered.TrySetResult();
        await gate.Released.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>A job whose handler pulls a Dependency's output, so a member can read its Workflow.</summary>
public sealed record PullingJob(string Handle);

public sealed class PullingHandler : IJobHandler<PullingJob>
{
    public async Task HandleAsync(PullingJob job, JobContext context, CancellationToken cancellationToken)
        => await context.GetDependencyOutputAsync(job.Handle, FailStopJsonContext.Default.PullingJob, cancellationToken);
}

[JsonSerializable(typeof(ParkedJob))]
[JsonSerializable(typeof(PullingJob))]
internal sealed partial class FailStopJsonContext : JsonSerializerContext;

/// <summary>
/// Collects the action tag of every violation counted under one trigger, and only that one. File-scope
/// rather than nested, because the Job Output tests assert on this same ledger's ZEROS: the fence check
/// they exercise must count nothing at all.
/// </summary>
public sealed class ViolationRecorder : IDisposable
{
    private readonly MeterListener _listener;

    public ViolationRecorder(InvariantTrigger trigger)
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == BackWaveDiagnostics.SourceName
                    && instrument.Name == "backwave.invariant.violations")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var pairs = tags.ToArray();
            if (pairs.FirstOrDefault(t => t.Key == "backwave.invariant.trigger").Value as string
                == trigger.ToString())
            {
                Measurements.Add(pairs.FirstOrDefault(t => t.Key == "backwave.invariant.action").Value as string);
            }
        });
        _listener.Start();
    }

    public ConcurrentBag<string?> Measurements { get; } = [];

    public void Dispose() => _listener.Dispose();
}

/// <summary>
/// The armed impossible-state checks, each driven through the real hosted pump against a store that
/// answers the way only a broken store could. Every check is asserted on all three of its surfaces: the
/// halted group's typed trigger, the Critical halt log, and the tagged violation counter.
/// </summary>
public class FailStopTriggerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(25);

    [Fact]
    public async Task ClaimThatReturnsATerminalJob_FailStops_WithClaimedJobTerminal()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { RewriteClaimedState = JobState.Succeeded };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.ClaimedJobTerminal);

        await using var app = BuildHost(store, logs, Group("workers"));
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("terminal"), dueTime: DateTimeOffset.UtcNow);

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.ClaimedJobTerminal);
        await app.StopAsync();
    }

    [Fact]
    public async Task ClaimThatReturnsMoreJobsThanItWasBoundTo_FailStops_WithClaimBatchOverrun()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { OverClaimBy = 1 };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.ClaimBatchOverrun);

        await using var app = BuildHost(store, logs, Group("workers"));
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("over-claimed"), dueTime: DateTimeOffset.UtcNow);

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.ClaimBatchOverrun);
        await app.StopAsync();
    }

    [Fact]
    public async Task OutcomeBatchAnsweredWithFewerRowsThanItWasGiven_FailStops_WithOutcomeBatchCountMismatch()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { DropOutcomeResults = 1 };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.OutcomeBatchCountMismatch);
        var gate = new ExecutionGate();
        gate.Released.SetResult();  // the handler runs straight through, so the outcome reports at once

        await using var app = BuildHost(store, logs, Group("workers"), gate);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("reported"), dueTime: DateTimeOffset.UtcNow);

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.OutcomeBatchCountMismatch);
        await app.StopAsync();
    }

    [Fact]
    public async Task HeartbeatAnsweredWithFewerRowsThanItWasGiven_FailStops_WithHeartbeatBatchCountMismatch()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { DropHeartbeatResults = 1 };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.HeartbeatBatchCountMismatch);
        var gate = new ExecutionGate();

        var group = Group("workers") with { HeartbeatInterval = TimeSpan.FromMilliseconds(50) };
        await using var app = BuildHost(store, logs, group, gate);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);

        // The heartbeat only carries job ids while something is executing, so park inside the handler.
        await gate.Entered.Task.WaitAsync(TestTimeout);
        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.HeartbeatBatchCountMismatch);

        gate.Released.TrySetResult();
        await app.StopAsync();
    }

    [Fact]
    public async Task FencedOutOutcome_Degrades_WithOutcomeFenceRejected_AndTheGroupKeepsRunning()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { FenceOutOutcomes = true };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.OutcomeFenceRejected);
        var gate = new ExecutionGate();
        gate.Released.SetResult();

        // A Lease that outlives the clock-skew allowance the pump carries. Inside that allowance the
        // pump reads a peer's legal expiry, not a contradiction, so the ledger must stay untouched.
        var group = Group("workers") with { LeaseDuration = TimeSpan.FromMinutes(2) };
        await using var app = BuildHost(store, logs, group, gate);
        await app.StartAsync();
        var jobId = await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("fenced"), dueTime: DateTimeOffset.UtcNow);

        await WaitForAsync(
            () => ValueTask.FromResult(!violations.Measurements.IsEmpty),
            "the fenced-out outcome to be counted");

        // Not a lost race: the Lease this pump believes it holds runs for another two minutes, so a store
        // answering "not this worker's" contradicts it. Counted and logged at Warning, group stays up.
        var violation = Assert.Single(violations.Measurements);
        Assert.Equal("Degrade", violation);
        // 2003 and ONLY 2003. The ids split by altitude: this site sits above the Hosting boundary, and
        // it is the only one of the pair that names the worker group - nothing puts the group on a log
        // scope. 1601 is the below-the-boundary band, so an operator who follows the split is paged once.
        var atGroupAltitude = Assert.Single(logs.Entries, e => e.EventId == 2003);
        Assert.Equal(LogLevel.Warning, atGroupAltitude.Level);
        Assert.Contains("workers", atGroupAltitude.Message);
        Assert.Contains(nameof(InvariantTrigger.OutcomeFenceRejected), atGroupAltitude.Message);
        Assert.Contains(jobId.ToString(), atGroupAltitude.Message);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 1601);
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().HaltedGroups);
        Assert.Equal(
            HttpStatusCode.OK, (await app.GetTestClient().GetAsync("/health")).StatusCode);

        await app.StopAsync();
    }

    [Fact]
    public async Task LiveWorkflowMemberWhoseWorkflowRowIsGone_Raises_WorkflowMemberWithoutWorkflow()
    {
        var store = new FaultableStore(new InMemoryJobStore());
        var member = new NewJob(
            Guid.NewGuid(), "pulling", ReadOnlyMemory<byte>.Empty, "default", DateTimeOffset.UtcNow);
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [member] }, DateTimeOffset.UtcNow));

        store.HideWorkflows = true;
        var resolver = new StoreDependencyResolver(store);
        var raised = await Assert.ThrowsAsync<InvariantViolationException>(
            async () => await resolver.ResolveAsync(member.JobId, "parent"));
        Assert.Equal(InvariantTrigger.WorkflowMemberWithoutWorkflow, raised.Trigger);
    }

    [Fact]
    public async Task TerminalWorkflowMemberWhoseWorkflowRowIsGone_ResolvesToNothing()
    {
        // Retention prunes a Workflow only once no job references it, so a terminal reader CAN legally
        // outlive its Workflow row between the resolver's two un-transacted reads. That race must not raise.
        var store = new FaultableStore(new InMemoryJobStore());
        var now = DateTimeOffset.UtcNow;
        var member = new NewJob(Guid.NewGuid(), "pulling", ReadOnlyMemory<byte>.Empty, "default", now);
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [member] }, now));
        await store.ClaimAsync(new ClaimRequest("w1", ["default"], 32, TimeSpan.FromMinutes(1), now));
        Assert.Equal(
            OutcomeResult.Applied,
            await store.ReportOutcomeAsync(member.JobId, "w1", 1, new JobOutcome.Success(), now));

        store.HideWorkflows = true;
        Assert.Null(await new StoreDependencyResolver(store).ResolveAsync(member.JobId, "parent"));
    }

    [Fact]
    public async Task WorkflowMemberWithoutWorkflow_RaisedInsideAHandler_FailStopsTheGroup()
    {
        // The resolver runs above the execution boundary, where every OTHER handler throw becomes job
        // data. This one may not: a live member whose Workflow row is gone proves an impossible state no
        // retry can fix, so it must reach the group's halt site rather than degrade into one more failed
        // Attempt. The execution is fire-and-forget, so the event channel carries it: the run completes
        // the writer with the violation, the pump's own read throws it, and the halt site classifies it
        // off the exception's own type exactly as it does an in-cycle one.
        var store = new FaultableStore(new InMemoryJobStore());
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.WorkflowMemberWithoutWorkflow);
        var spans = new ConcurrentBag<Activity>();
        using var listener = ListenToBackWave(spans);
        var now = DateTimeOffset.UtcNow;
        var member = new NewJob(Guid.NewGuid(), "pulling", JobPayload(new PullingJob("parent")), "default", now);
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [member] }, now));
        store.HideWorkflows = true;

        await using var app = BuildHost(store, logs, Group("workers"));
        await app.StartAsync();

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.WorkflowMemberWithoutWorkflow);

        // The halting Attempt reports nothing - a halted pump writes no more to the store - so the member
        // stays Leased and lapses for a healthy node to inherit, exactly as every other halt leaves it.
        var monitor = app.Services.GetRequiredService<BackWaveMonitor>();
        Assert.Equal(JobState.Leased, (await monitor.GetJobAsync(member.JobId))!.State);
        await app.StopAsync();

        // The halting Attempt's process span closes with a verdict, not as a normal close: a trace reader
        // sees the halt on the span itself, with the violation as its error.type and exception event.
        var process = Assert.Single(spans, a =>
            a.OperationName == "process" && Equals(a.GetTagItem("messaging.destination.template"), "pulling"));
        Assert.Equal(ActivityStatusCode.Error, process.Status);
        Assert.Equal(typeof(InvariantViolationException).FullName, process.GetTagItem("error.type"));
        Assert.Single(process.Events, e => e.Name == "exception");
    }

    private static ActivityListener ListenToBackWave(ConcurrentBag<Activity> stopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackWaveDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    [Fact]
    public async Task FenceRefusingALeaseThisPumpWatchedLapse_IsNotCounted_AndLogsAtDebug()
    {
        // The benign half of the fence answer, and the one a healthy fleet actually produces: the Lease
        // lapsed before its outcome could be reported, so another node owns the job now and the store is
        // right to refuse the write. The invariant ledger is the surface a promotion rule reads FOR ZEROS,
        // so this path must leave it untouched.
        var store = new FaultableStore(new InMemoryJobStore()) { FenceOutOutcomes = true };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.OutcomeFenceRejected);
        var gate = new ExecutionGate();
        var clock = new ShiftableTimeProvider();

        // The same Lease the contradiction test grants, well past the skew allowance: without the clock
        // shift below this outcome IS a contradiction and the test fails on the Degrade. The lapse is
        // driven on the pump's own clock, and the maintenance sweep is parked so the shift cannot expire
        // the Lease behind the handler's back and hand the job to a second execution.
        var group = Group("workers") with
        {
            LeaseDuration = TimeSpan.FromMinutes(2),
            MaintenanceInterval = TimeSpan.FromHours(1),
        };
        await using var app = BuildHost(store, logs, group, gate, clock);
        await app.StartAsync();
        var jobId = await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("lapsed"), dueTime: DateTimeOffset.UtcNow);

        await gate.Entered.Task.WaitAsync(TestTimeout);
        clock.Shift(TimeSpan.FromMinutes(3));  // the pump watches its own 2 min belief lapse
        gate.Released.SetResult();

        await WaitForAsync(
            () => ValueTask.FromResult(logs.Entries.Any(e => e.EventId == 1208)),
            "the fenced-out outcome to be logged at Debug");

        var debug = Assert.Single(logs.Entries, e => e.EventId == 1208);
        Assert.Equal(LogLevel.Debug, debug.Level);
        Assert.Contains(jobId.ToString(), debug.Message);
        Assert.Empty(violations.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.EventId is 1601 or 2003);
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().HaltedGroups);

        await app.StopAsync();
    }

    [Fact]
    public async Task InvariantRaisedByTheShutdownHandBack_FailStops_InsteadOfReadingAsAHiccup()
    {
        // Every adapter can raise a named check out of its relinquish path, and the hand-back's blanket
        // catch would have logged that as a routine shutdown hiccup, left the group green, and lost the
        // trigger nothing else records. It has to reach the halt site like any other proven violation.
        var store = new FaultableStore(new InMemoryJobStore())
        {
            RelinquishInvariant = InvariantTrigger.DanglingGatingEdge,
        };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.DanglingGatingEdge);
        var gate = new ExecutionGate();  // parked, so the pump still holds a Lease to hand back

        await using var app = BuildHost(store, logs, Group("workers"), gate);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("held"), dueTime: DateTimeOffset.UtcNow);
        await gate.Entered.Task.WaitAsync(TestTimeout);

        await app.StopAsync().WaitAsync(TestTimeout);  // a halt still never blocks the host from exiting

        Assert.Equal(1, store.RelinquishCalls);
        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.DanglingGatingEdge);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 1206);  // NOT the shutdown-hiccup warning
    }

    // --- UnclassifiedStoreFaults = Degrade: store faults ride out, everything else still halts ----------

    [Fact]
    public async Task UnclassifiedClaimFault_UnderDegrade_ReadsDegradedThenHealthy_AndEveryJobCompletes()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { UnclassifiedClaimFaults = int.MaxValue };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var gate = new ExecutionGate();
        gate.Released.SetResult();

        await using var app = BuildHost(store, logs, Degrading("workers"), gate);
        await app.StartAsync();
        var client = app.Services.GetRequiredService<BackWaveClient>();
        var monitor = app.Services.GetRequiredService<BackWaveMonitor>();
        var health = app.Services.GetRequiredService<BackWaveHealth>();
        var check = new BackWaveHealthCheck(health);
        var jobIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            jobIds.Add(await client.EnqueueAsync(new ParkedJob($"job-{i}"), dueTime: DateTimeOffset.UtcNow));
        }

        await WaitForAsync(
            () => ValueTask.FromResult(health.DegradedGroups.ContainsKey("workers")),
            "the faulting claims to mark the group degraded");
        Assert.Equal(HealthStatus.Degraded, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.StartsWith(nameof(InvalidOperationException), health.DegradedGroups["workers"]);

        store.UnclassifiedClaimFaults = 0;
        await WaitForAsync(
            async () =>
            {
                foreach (var jobId in jobIds)
                {
                    if ((await monitor.GetJobAsync(jobId))?.State != JobState.Succeeded)
                    {
                        return false;
                    }
                }
                return true;
            },
            "every queued job to succeed once the store recovers");
        await WaitForAsync(
            () => ValueTask.FromResult(health.DegradedGroups.Count == 0),
            "a clean cycle to clear the degraded mark");
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);

        Assert.Empty(health.HaltedGroups);
        Assert.Empty(halted.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Critical);
        var degraded = logs.Entries.Where(e => e.EventId == 2005).ToList();
        Assert.NotEmpty(degraded);
        Assert.All(degraded, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.All(degraded, e => Assert.IsType<InvalidOperationException>(e.Exception));
        Assert.All(degraded, e => Assert.Contains("workers", e.Message));
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 1301);

        await app.StopAsync();
    }

    [Fact]
    public async Task UnclassifiedHeartbeatAndReportFaults_UnderDegrade_HeartbeatsRenewAgain_AndTheJobStillReachesATerminalState()
    {
        var store = new FaultableStore(new InMemoryJobStore())
        {
            UnclassifiedHeartbeatFaults = 3,
            UnclassifiedReportFaults = 1,
        };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var gate = new ExecutionGate();

        // A faulted report drops its outcome, as a transient one does: the job reaches its terminal state
        // through the lapsed Lease and a second Attempt, so keep that path short.
        var group = Degrading("workers") with
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(25),
            LeaseDuration = TimeSpan.FromSeconds(1),
            MaintenanceInterval = TimeSpan.FromMilliseconds(100),
            RetryPolicy = new RetryPolicy { MaxAttempts = 5, Backoff = _ => TimeSpan.FromMilliseconds(50) },
        };
        await using var app = BuildHost(store, logs, group, gate);
        await app.StartAsync();
        var jobId = await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);

        // A heartbeat carries job ids only while something executes, so park inside the handler.
        await gate.Entered.Task.WaitAsync(TestTimeout);
        await WaitForAsync(
            () => ValueTask.FromResult(store.UnclassifiedHeartbeatFaults <= 0),
            "the heartbeats to fault and recover");
        await WaitForAsync(
            () => ValueTask.FromResult(store.RenewingHeartbeats > 0),
            "a heartbeat to renew the Lease after the faults stop");
        gate.Released.SetResult();

        var monitor = app.Services.GetRequiredService<BackWaveMonitor>();
        await WaitForAsync(
            async () => (await monitor.GetJobAsync(jobId))?.State == JobState.Succeeded,
            "the job to succeed once the outcome reports recover");
        // At least one Attempt more than the first: the faulted report dropped its outcome. A slow runner can
        // also lapse the Lease during the heartbeat faults, which adds one more.
        Assert.InRange((await monitor.GetJobAsync(jobId))!.Attempt, 2, 3);

        var health = app.Services.GetRequiredService<BackWaveHealth>();
        Assert.Empty(health.HaltedGroups);
        Assert.Empty(halted.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Critical);
        var degraded = logs.Entries.Where(e => e.EventId == 2005).ToList();
        Assert.Contains(degraded, e => e.Exception!.Message.Contains("heartbeat"));
        Assert.Contains(degraded, e => e.Exception!.Message.Contains("report outcomes"));

        await app.StopAsync();
    }

    [Theory]
    [InlineData("expire leases")]
    [InlineData("purge terminal")]
    [InlineData("list schedules")]
    [InlineData("mint due")]
    public async Task UnclassifiedMaintenanceFault_UnderDegrade_KeepsTheGroupRunning(string operation)
    {
        var store = new FaultableStore(new InMemoryJobStore())
        {
            UnclassifiedMaintenanceOperation = operation,
            UnclassifiedMaintenanceFaults = 1,
        };
        // Mint runs only when a schedule is due, so give it one whose next tick has already passed.
        await store.UpsertScheduleAsync(new ScheduleRecord
        {
            ScheduleId = "due",
            Cron = Cron.Hourly().Canonical,
            WireName = "parked",
            Payload = JsonSerializer.SerializeToUtf8Bytes(new ParkedJob("minted"), FailStopJsonContext.Default.ParkedJob),
            Queue = "default",
            Cursor = DateTimeOffset.UtcNow.AddHours(-2),
        });
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var gate = new ExecutionGate();
        gate.Released.SetResult();

        await using var app = BuildHost(store, logs, Degrading("workers"), gate);
        await app.StartAsync();
        await WaitForAsync(
            () => ValueTask.FromResult(
                logs.Entries.Any(e => e.EventId == 2005 && e.Exception!.Message.Contains(operation))),
            $"the {operation} fault to degrade the group with event 2005");

        var monitor = app.Services.GetRequiredService<BackWaveMonitor>();
        var jobId = await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("after"), dueTime: DateTimeOffset.UtcNow);
        await WaitForAsync(
            async () => (await monitor.GetJobAsync(jobId))?.State == JobState.Succeeded,
            "a job enqueued after the faults to succeed");

        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().HaltedGroups);
        Assert.Empty(halted.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Critical);

        await app.StopAsync();
    }

    [Fact]
    public async Task CancellationFromAStoreCallDuringShutdown_UnderDegrade_IsACleanStop()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { ClaimsHangUntilCancelled = true };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");

        await using var app = BuildHost(store, logs, Degrading("workers"));
        await app.StartAsync();
        await store.HangingClaimEntered.WaitAsync(TestTimeout);
        await app.StopAsync();

        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().HaltedGroups);
        Assert.Empty(halted.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 2005);
    }

    public static TheoryData<string, UnclassifiedStoreFaultAction> CutShortStoreCalls() => new()
    {
        { "purge terminal", UnclassifiedStoreFaultAction.Halt },
        { "purge terminal", UnclassifiedStoreFaultAction.Degrade },
        { "expire leases", UnclassifiedStoreFaultAction.Halt },
        { "expire leases", UnclassifiedStoreFaultAction.Degrade },
        { "heartbeat", UnclassifiedStoreFaultAction.Halt },
        { "heartbeat", UnclassifiedStoreFaultAction.Degrade },
    };

    [Theory]
    [MemberData(nameof(CutShortStoreCalls))]
    public async Task AStopThatCutsAStoreCallShort_IsACleanStop_EvenWhenTheStoreThrowsAProviderFault(
        string operation, UnclassifiedStoreFaultAction unclassified)
    {
        var store = new FaultableStore(new InMemoryJobStore()) { ParkedOperation = operation };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var group = Group("workers") with
        {
            UnclassifiedStoreFaults = unclassified,
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        };

        await using var app = BuildHost(store, logs, group);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);
        await store.ParkedCallEntered.WaitAsync(TestTimeout);
        await app.StopAsync();

        AssertStoppedCleanly(app, logs, halted, store);
    }

    [Theory]
    [InlineData("purge terminal")]
    [InlineData("expire leases")]
    [InlineData("heartbeat")]
    public async Task AStopThatCutsAStoreCallShort_IsACleanStop_EvenWhenTheStoreReportsATransientFault(string operation)
    {
        var store = new FaultableStore(new InMemoryJobStore())
        {
            ParkedOperation = operation,
            ParkedCallFault = _ => new TransientStoreException(),
        };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var group = Group("workers") with { HeartbeatInterval = TimeSpan.FromMilliseconds(50) };

        await using var app = BuildHost(store, logs, group);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);
        await store.ParkedCallEntered.WaitAsync(TestTimeout);
        await app.StopAsync();

        AssertStoppedCleanly(app, logs, halted, store);
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().DegradedGroups);
    }

    [Theory]
    [InlineData(UnclassifiedStoreFaultAction.Halt)]
    [InlineData(UnclassifiedStoreFaultAction.Degrade)]
    public async Task AStopThatCutsAClaimShort_WhileThePumpIsBusy_IsACleanStop(UnclassifiedStoreFaultAction unclassified)
    {
        var store = new FaultableStore(new InMemoryJobStore()) { ParkedOperation = "claim" };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var group = Group("workers") with { UnclassifiedStoreFaults = unclassified, MaintenanceInterval = TimeSpan.Zero };

        await using var app = BuildHost(store, logs, group);
        await app.StartAsync();
        await store.ParkedCallEntered.WaitAsync(TestTimeout);

        // Keep the pump inside a later poll's maintenance, so the claim's answer queues behind that step and
        // the pump steps it after the stop instead of leaving on an empty queue.
        store.HoldScheduleLists = true;
        await store.HeldScheduleListEntered.WaitAsync(TestTimeout);
        var stopping = app.StopAsync();
        await store.ParkedCallFaulted.WaitAsync(TestTimeout);
        await Task.Delay(100);
        store.ReleaseScheduleLists();
        await stopping.WaitAsync(TestTimeout);

        AssertStoppedCleanly(app, logs, halted, store);
    }

    [Theory]
    [InlineData("purge terminal")]
    [InlineData("expire leases")]
    [InlineData("heartbeat")]
    public async Task AStopThatCutsAStoreCallShort_IsACleanStop_EvenWhenTheCancellationWrapsATransientFault(
        string operation)
    {
        var store = new FaultableStore(new InMemoryJobStore())
        {
            ParkedOperation = operation,
            ParkedCallFault = CancellationOverTransient,
        };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var group = Group("workers") with { HeartbeatInterval = TimeSpan.FromMilliseconds(50) };

        await using var app = BuildHost(store, logs, group);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);
        await store.ParkedCallEntered.WaitAsync(TestTimeout);
        await app.StopAsync();

        AssertStoppedCleanly(app, logs, halted, store);
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().DegradedGroups);
        var cut = Assert.Single(logs.Entries, e => e.EventId == 2007);
        Assert.Equal(LogLevel.Debug, cut.Level);
        Assert.IsType<TransientStoreException>(cut.Exception?.InnerException);
    }

    [Fact]
    public async Task AStopThatCutsAClaimShort_WhileThePumpIsBusy_IsACleanStop_EvenWhenTheCancellationWrapsATransientFault()
    {
        var store = new FaultableStore(new InMemoryJobStore())
        {
            ParkedOperation = "claim",
            ParkedCallFault = CancellationOverTransient,
        };
        var logs = new CapturingLoggerProvider();
        using var halted = new HaltedPumpRecorder("workers");
        var group = Group("workers") with { MaintenanceInterval = TimeSpan.Zero };

        await using var app = BuildHost(store, logs, group);
        await app.StartAsync();
        await store.ParkedCallEntered.WaitAsync(TestTimeout);

        store.HoldScheduleLists = true;
        await store.HeldScheduleListEntered.WaitAsync(TestTimeout);
        var stopping = app.StopAsync();
        await store.ParkedCallFaulted.WaitAsync(TestTimeout);
        await Task.Delay(100);
        store.ReleaseScheduleLists();
        await stopping.WaitAsync(TestTimeout);

        AssertStoppedCleanly(app, logs, halted, store);
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().DegradedGroups);
    }

    [Fact]
    public async Task AStopThatCutsAStoreCallShort_LogsTheProviderFault_AtDebug()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { ParkedOperation = "purge terminal" };
        var logs = new CapturingLoggerProvider();

        await using var app = BuildHost(store, logs, Group("workers"));
        await app.StartAsync();
        await store.ParkedCallEntered.WaitAsync(TestTimeout);
        await app.StopAsync();

        var cut = Assert.Single(logs.Entries, e => e.Exception is CancelledCommandException);
        Assert.Equal(LogLevel.Debug, cut.Level);
        Assert.Contains("workers", cut.Message);
    }

    [Theory]
    [InlineData("purge terminal")]
    [InlineData("expire leases")]
    [InlineData("heartbeat")]
    [InlineData("claim")]
    public async Task AProviderFaultRaisedBeforeAnyStop_StillFailStops_AndTheStopAfterItHandsNothingBack(string operation)
    {
        var store = new FaultableStore(new InMemoryJobStore()) { UnclassifiedFaultsAreProviderFaults = true };
        if (operation == "heartbeat")
        {
            store.UnclassifiedHeartbeatFaults = 1;
        }
        else if (operation == "claim")
        {
            store.UnclassifiedClaimFaults = 1;
        }
        else
        {
            store.UnclassifiedMaintenanceOperation = operation;
            store.UnclassifiedMaintenanceFaults = 1;
        }
        var logs = new CapturingLoggerProvider();
        var gate = new ExecutionGate();

        await using var app = BuildHost(
            store, logs, Group("workers") with { HeartbeatInterval = TimeSpan.FromMilliseconds(50) }, gate);
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("parked"), dueTime: DateTimeOffset.UtcNow);
        var health = app.Services.GetRequiredService<BackWaveHealth>();
        await WaitForAsync(
            () => ValueTask.FromResult(health.HaltedGroups.ContainsKey("workers")),
            $"the Worker Group to fail-stop on the {operation} fault");
        await app.StopAsync();

        var critical = Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Equal(2001, critical.EventId);
        Assert.IsType<TerminalStoreException>(critical.Exception);
        Assert.True(health.HaltedGroups.ContainsKey("workers"));
        Assert.Equal(0, store.RelinquishCalls);
        gate.Released.TrySetResult();
    }

    // What the SQLite adapter throws for a busy wait the stop cuts short.
    private static Exception CancellationOverTransient(CancellationToken cancellationToken)
        => new OperationCanceledException("cut short", new TransientStoreException(), cancellationToken);

    private static void AssertStoppedCleanly(
        WebApplication app, CapturingLoggerProvider logs, HaltedPumpRecorder halted, FaultableStore store)
    {
        Assert.Empty(app.Services.GetRequiredService<BackWaveHealth>().HaltedGroups);
        Assert.Empty(halted.Measurements);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(1, store.RelinquishCalls);
    }

    [Fact]
    public async Task NamedInvariantThrownByTheStore_UnderDegrade_StillFailStops()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { ClaimInvariant = InvariantTrigger.ClaimedJobTerminal };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.ClaimedJobTerminal);

        await using var app = BuildHost(store, logs, Degrading("workers"));
        await app.StartAsync();

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.ClaimedJobTerminal);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 2005);
        await app.StopAsync();
    }

    [Fact]
    public async Task NamedInvariantOnAStoreResult_UnderDegrade_StillFailStops()
    {
        var store = new FaultableStore(new InMemoryJobStore()) { RewriteClaimedState = JobState.Succeeded };
        var logs = new CapturingLoggerProvider();
        using var violations = new ViolationRecorder(InvariantTrigger.ClaimedJobTerminal);

        await using var app = BuildHost(store, logs, Degrading("workers"));
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("terminal"), dueTime: DateTimeOffset.UtcNow);

        await AssertHaltedAsync(app, logs, violations, InvariantTrigger.ClaimedJobTerminal);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 2005);
        await app.StopAsync();
    }

    [Fact]
    public async Task FaultRaisedBesideAStoreCallButNotByIt_UnderDegrade_StillFailStops()
    {
        // The sweep's own "reclaimed" log runs inside the pump's command executor, right after the store
        // answered. A fault there is the pump's, not the store's, so Degrade must not ride it out.
        var store = new FaultableStore(new InMemoryJobStore());
        var logs = new CapturingLoggerProvider();
        var gate = new ExecutionGate();

        var group = Degrading("workers") with
        {
            LeaseDuration = TimeSpan.FromSeconds(1),
            MaintenanceInterval = TimeSpan.FromMilliseconds(100),
        };
        await using var app = BuildHost(store, logs, group, gate, extraLogs: new ThrowingLoggerProvider(LeasesReclaimedEventId));
        await app.StartAsync();
        await app.Services.GetRequiredService<BackWaveClient>()
            .EnqueueAsync(new ParkedJob("lapsing"), dueTime: DateTimeOffset.UtcNow);

        var health = app.Services.GetRequiredService<BackWaveHealth>();
        await WaitForAsync(
            () => ValueTask.FromResult(health.HaltedGroups.ContainsKey("workers")),
            "the Worker Group to fail-stop on the fault its own log raised");
        Assert.Null(health.HaltedGroups["workers"].Trigger);
        Assert.Equal(2001, Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical).EventId);
        Assert.DoesNotContain(logs.Entries, e => e.EventId == 2005);

        gate.Released.TrySetResult();
        await app.StopAsync();
    }

    // --- harness ---------------------------------------------------------------------------------

    private static ReadOnlyMemory<byte> JobPayload(PullingJob job)
        => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(job, FailStopJsonContext.Default.PullingJob);

    private static async Task AssertHaltedAsync(
        WebApplication app, CapturingLoggerProvider logs, ViolationRecorder violations, InvariantTrigger expected)
    {
        var health = app.Services.GetRequiredService<BackWaveHealth>();
        await WaitForAsync(
            () => ValueTask.FromResult(health.HaltedGroups.ContainsKey("workers")),
            $"the Worker Group to fail-stop on {expected}");

        // One id, three surfaces: the halted state's typed component, the Critical halt log, and the counter.
        Assert.Equal(expected, health.HaltedGroups["workers"].Trigger);
        var critical = Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Equal(2001, critical.EventId);
        Assert.Contains(expected.ToString(), critical.Message);
        Assert.Equal("Halt", Assert.Single(violations.Measurements));
    }

    private static WorkerGroupOptions Group(string name) => new()
    {
        Name = name,
        Policy = new DispatchPolicy.Strict(["default"]),
        PollInterval = FastPoll,
        LeaseDuration = TimeSpan.FromSeconds(5),
        HeartbeatInterval = TimeSpan.FromMinutes(10),  // never fires unless a test asks for it
    };

    private static WorkerGroupOptions Degrading(string name)
        => Group(name) with { UnclassifiedStoreFaults = UnclassifiedStoreFaultAction.Degrade };

    private const int LeasesReclaimedEventId = 1204;

    private static WebApplication BuildHost(
        IJobStore store, ILoggerProvider logs, WorkerGroupOptions group, ExecutionGate? gate = null,
        TimeProvider? clock = null, ILoggerProvider? extraLogs = null)
    {
        var registry = new JobRegistry(
        [
            JobRegistration.Create<ParkedJob, ParkedHandler>(
                "parked", FailStopJsonContext.Default.ParkedJob, "default"),
            JobRegistration.Create<PullingJob, PullingHandler>(
                "pulling", FailStopJsonContext.Default.PullingJob, "default"),
        ]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(logs);
        if (extraLogs is not null)
        {
            builder.Logging.AddProvider(extraLogs);
        }
        builder.Logging.SetMinimumLevel(LogLevel.Debug);  // the benign fence path logs there and nowhere else
        builder.Services.AddSingleton(gate ?? new ExecutionGate());
        if (clock is not null)
        {
            builder.Services.AddSingleton(clock);
        }
        builder.Services.AddTransient<IJobHandler<ParkedJob>, ParkedHandler>();
        builder.Services.AddTransient<IJobHandler<PullingJob>, PullingHandler>();
        builder.Services.AddBackWave(backwave =>
        {
            backwave.UseStore(store).UseRegistry(registry);
            backwave.AddWorkerGroup(group);
        });
        builder.Services.AddHealthChecks().AddCheck<BackWaveHealthCheck>("backwave");

        var app = builder.Build();
        app.MapHealthChecks("/health");
        return app;
    }

    private static async Task WaitForAsync(Func<ValueTask<bool>> condition, string description)
    {
        var deadline = DateTimeOffset.UtcNow + TestTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }
            await Task.Delay(25);
        }
        Assert.Fail($"Timed out waiting for: {description}");
    }
}

/// <summary>A logger that throws when one event is written, to raise a fault from the pump's own code.</summary>
public sealed class ThrowingLoggerProvider(int eventId) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ThrowingLogger(eventId);

    public void Dispose() { }

    private sealed class ThrowingLogger(int eventId) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (id.Id == eventId)
            {
                throw new InvalidOperationException($"forced fault writing event {eventId}");
            }
        }
    }
}
