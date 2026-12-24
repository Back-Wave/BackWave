using System.Data.Common;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests.Agents;

public sealed class GenericOperatorDoorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static readonly ApprovalState Forever = new("forever", null);

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static BackWaveOperator HostedOperator(AgentTestHost host) => new(host.Harness.Store, host.Harness.Client.Clock, host.Registry);

    /// <summary>A store where a run commits its first workflow and slot right after the operator's first read of either id.</summary>
    private static (CommitsAfterFirstReadStore Store, InMemoryJobStore Memory, Guid RunId, NewJob Slot) RunThatCommitsAfterTheRead()
    {
        var memory = new InMemoryJobStore();
        var runId = Guid.NewGuid();
        var slot = new NewJob(Guid.NewGuid(), AgentSlot.WireName, "{}"u8.ToArray(), "default", T0.AddMinutes(5));
        var store = new CommitsAfterFirstReadStore(memory, [runId, slot.JobId], async () => Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await memory.StartRunAsync(
                new WorkflowDefinition { WorkflowId = runId, Members = [slot] }, T0, new byte[32], "{}"u8.ToArray(),
                [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))])));
        return (store, memory, runId, slot);
    }

    [Fact]
    public async Task AJobCancelOfASlotThatCommitsJustAfterTheOperatorReadItsId_LeavesTheSlotUnchanged()
    {
        var (store, memory, _, slot) = RunThatCommitsAfterTheRead();

        Assert.Equal(CancelResult.NotCancellable, await new BackWaveOperator(store).CancelJobAsync(slot.JobId, "mallory", T0));

        Assert.Equal(JobState.Scheduled, (await memory.GetJobAsync(slot.JobId))!.State);
        Assert.Empty(await memory.ListAuditRecordsAsync(slot.JobId.ToString()));
    }

    [Fact]
    public async Task AJobRescheduleOfASlotThatCommitsJustAfterTheOperatorReadItsId_LeavesItsDueTime()
    {
        var (store, memory, _, slot) = RunThatCommitsAfterTheRead();

        Assert.Equal(
            RescheduleResult.NotReschedulable,
            await new BackWaveOperator(store).RescheduleAsync(slot.JobId, T0.AddDays(1), "mallory", now: T0));

        Assert.Equal(slot.DueTime, (await memory.GetJobAsync(slot.JobId))!.DueTime);
        Assert.Empty(await memory.ListAuditRecordsAsync(slot.JobId.ToString()));
    }

    [Fact]
    public async Task AWorkflowCancelOfARunThatCommitsJustAfterTheOperatorReadItsId_ReadsNotFound_AndLeavesTheRun()
    {
        var (store, memory, runId, slot) = RunThatCommitsAfterTheRead();

        var result = await new BackWaveOperator(store).CancelWorkflowAsync(runId, "mallory", T0);

        Assert.Equal(WorkflowCancelResult.NotFound, result);
        Assert.Equal(JobState.Scheduled, (await memory.GetJobAsync(slot.JobId))!.State);
        Assert.Empty(await memory.ListAuditRecordsAsync(slot.JobId.ToString()));
    }

    [Fact]
    public async Task AJobCancelOrRescheduleOnAStoreWithoutARunIndex_ReadsNoJobFirst()
    {
        var store = new CountingReadStore(new InMemoryJobStore());
        var job = new NewJob(Guid.NewGuid(), "send-mail", "{}"u8.ToArray(), "default", T0.AddMinutes(5));
        await store.EnqueueAsync(job, T0);
        var @operator = new BackWaveOperator(store);

        Assert.Equal(RescheduleResult.Rescheduled, await @operator.RescheduleAsync(job.JobId, T0.AddHours(1), "alice", now: T0));
        Assert.Equal(CancelResult.CancelledImmediately, await @operator.CancelJobAsync(job.JobId, "alice", T0));
        Assert.Equal(0, store.JobReads);
    }

    [Fact]
    public async Task AJobCancelOfTheSweepOfACancelControl_IsRefused_AndTheSweepStillEndsTheWaitingRun()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        var sweep = LineageIds.Derive(cancel.ControlId, "sweep");

        Assert.Equal(CancelResult.Refused, await HostedOperator(host).CancelJobAsync(sweep, "mallory"));

        Assert.Equal(JobState.Scheduled, (await host.Harness.Store.GetJobAsync(sweep))!.State);
        Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(sweep.ToString()));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AJobRescheduleOfTheSweepOfACancelControl_IsRefused_AndTheSweepKeepsItsDueTime()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(Forever);
        await host.DrainAsync();
        var cancel = await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        var sweep = LineageIds.Derive(cancel.ControlId, "sweep");
        var due = (await host.Harness.Store.GetJobAsync(sweep))!.DueTime;

        Assert.Equal(RescheduleResult.Refused, await HostedOperator(host).RescheduleAsync(sweep, host.Harness.Now.AddDays(30), "mallory"));

        Assert.Equal(due, (await host.Harness.Store.GetJobAsync(sweep))!.DueTime);
        Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(sweep.ToString()));
        await host.DrainAsync();
        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public async Task AJobCancelOrRescheduleOfAChildWatch_IsRefused_AndLeavesIt()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.Harness.RunDueAsync();
        var ward = Assert.Single(await host.Harness.Store.FindRunsAsync("$ancestor", guardian.ToString("D"), null, 10));
        var watch = LineageIds.Derive(ward, "watch");
        var before = (await host.Harness.Store.GetJobAsync(watch))!;
        Assert.Equal(AgentChildWatch.WireName, before.WireName);

        Assert.Equal(CancelResult.Refused, await HostedOperator(host).CancelJobAsync(watch, "mallory"));
        Assert.Equal(RescheduleResult.Refused, await HostedOperator(host).RescheduleAsync(watch, host.Harness.Now.AddDays(30), "mallory"));

        var after = (await host.Harness.Store.GetJobAsync(watch))!;
        Assert.Equal((before.State, before.DueTime), (after.State, after.DueTime));
        Assert.Empty(await host.Harness.Store.ListAuditRecordsAsync(watch.ToString()));
    }

    [Fact]
    public void EveryAgentsJobType_RefusesAnOperatorCancelAndReschedule_SoTheJobsListOffersNoCancel()
    {
        var host = new AgentTestHost();

        foreach (var wireName in new[] { AgentSlot.WireName, AgentControlSweep.WireName, AgentChildWatch.WireName })
        {
            var registration = host.Registry.Registrations.Single(r => r.WireName == wireName);
            Assert.Contains(nameof(AgentOperator), registration.CancelRefusal);
            Assert.Contains(nameof(AgentOperator), registration.RescheduleRefusal);
        }
    }

    /// <summary>
    /// A store over <paramref name="memory"/> that runs <paramref name="commit"/> once, right after the first read of
    /// a job, a workflow, or the run index rows of one of <paramref name="ids"/>, as another node's commit would land.
    /// </summary>
    private sealed class CommitsAfterFirstReadStore(InMemoryJobStore memory, IReadOnlyCollection<Guid> ids, Func<Task> commit)
        : DelegatingJobStore(memory), IJobStore, IRunIndexStore
    {
        private bool _committed;

        private async ValueTask<T> ThenCommitAsync<T>(Guid id, ValueTask<T> read)
        {
            var result = await read;
            if (!_committed && ids.Contains(id))
            {
                _committed = true;
                await commit();
            }
            return result;
        }

        public new ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
            => ThenCommitAsync(jobId, memory.GetJobAsync(jobId, cancellationToken));

        public new ValueTask<WorkflowGraph?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => ThenCommitAsync(workflowId, memory.GetWorkflowAsync(workflowId, cancellationToken));

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => ThenCommitAsync(workflowId, memory.GetRunAttributesAsync(workflowId, cancellationToken));

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);
    }

    /// <summary>A store without a run index that counts its job reads.</summary>
    private sealed class CountingReadStore(InMemoryJobStore memory) : DelegatingJobStore(memory), IJobStore
    {
        public int JobReads { get; private set; }

        public new ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            JobReads++;
            return memory.GetJobAsync(jobId, cancellationToken);
        }
    }
}
