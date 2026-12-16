using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.18 Agent controls ────────────────────────────────────────────────────

    /// <summary>
    /// Gates an agent controls clause on <see cref="ConformanceCapabilities.AgentControls"/>. Fails the clause
    /// when the declaration and the store disagree, in either direction; otherwise writes the "skipped" line
    /// when the capability is not declared.
    /// </summary>
    private bool ProvidesAgentControls(
        IJobStore store, [NotNullWhen(true)] out IAgentControlStore? controls, [CallerMemberName] string clause = "")
    {
        controls = store as IAgentControlStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.AgentControls);
        if (declared && controls is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.AgentControls}, but the store does "
                + $"not implement {nameof(IAgentControlStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.AgentControls} from {nameof(Capabilities)}.");
        }
        if (controls is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IAgentControlStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.AgentControls}. Add {ConformanceCapabilities.AgentControls} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.AgentControls, clause);
    }

    private static NewControl Control(
        ControlVerb verb = ControlVerb.Disable, string scopeKey = "tenant", string scopeValue = "acme",
        ControlScopeKind kind = ControlScopeKind.Attribute, string reason = "incident")
        => new()
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = kind,
            ScopeKey = scopeKey,
            ScopeValue = scopeValue,
            Verb = verb,
            Actor = "alice",
            Reason = reason,
        };

    /// <summary>
    /// Certifies that an apply writes an active row with the epoch it moved to, one more than before, and that
    /// the epoch alone and the full read agree. The epoch starts at 0.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_AnApply_MovesTheEpoch_AndTheRowRecordsIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        Assert.Equal(0, await controls.ReadControlEpochAsync());
        var first = Control();
        var second = Control(ControlVerb.Revoke, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level) with { Capability = "payments" };

        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(first, null, T0));
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(second, null, T0.AddSeconds(1)));

        Assert.Equal(2, await controls.ReadControlEpochAsync());
        var read = await controls.ReadControlsAsync();
        Assert.Equal(2, read.Epoch);
        Assert.Equal([1L, 2L], read.Active.OrderBy(c => c.Epoch).Select(c => c.Epoch));
        var stored = (await controls.GetControlAsync(second.ControlId))!;
        Assert.Equal(
            (second.ScopeKind, second.ScopeKey, second.ScopeValue, second.Verb, second.Capability, second.Actor, second.Reason, T0.AddSeconds(1), 2L, (DateTimeOffset?)null),
            (stored.ScopeKind, stored.ScopeKey, stored.ScopeValue, stored.Verb, stored.Capability, stored.Actor, stored.Reason, stored.CreatedAt, stored.Epoch, stored.LiftedAt));
    }

    /// <summary>
    /// Certifies that an apply is keyed by its control id: the same control again is AlreadyPresent, other
    /// content under the same id is a Conflict, and neither moves the epoch or enqueues its job.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_ARepeatIsAlreadyPresent_AndOtherContentConflicts()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var control = Control();
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(control, null, T0));
        var repeatJob = Job();
        var conflictJob = Job();

        Assert.Equal(ControlApplyResult.AlreadyPresent, await controls.ApplyControlAsync(control, repeatJob, T0.AddSeconds(1)));
        Assert.Equal(ControlApplyResult.Conflict, await controls.ApplyControlAsync(control with { Reason = "other" }, conflictJob, T0.AddSeconds(2)));

        Assert.Equal(1, await controls.ReadControlEpochAsync());
        Assert.Equal("incident", Assert.Single((await controls.ReadControlsAsync()).Active).Reason);
        Assert.Null(await store.GetJobAsync(repeatJob.JobId));
        Assert.Null(await store.GetJobAsync(conflictJob.JobId));
    }

    /// <summary>
    /// Certifies that a control on an execution keeps the child run the caller names for it, in the row and in the
    /// active read, that a repeat with the same child run is AlreadyPresent, that another child run or none under
    /// the same id is a Conflict, and that a control at any other scope that names a child run is rejected and
    /// writes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_AnExecutionControl_KeepsItsChildRun_AndNoOtherScopeNamesOne()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var child = Guid.NewGuid();
        var control = Control(ControlVerb.Disable, "execution", Guid.NewGuid().ToString("D"), ControlScopeKind.Level) with { ChildRunId = child };

        var withoutChild = Control(ControlVerb.Disable, "execution", Guid.NewGuid().ToString("D"), ControlScopeKind.Level);

        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(control, null, T0));
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(withoutChild, null, T0));
        Assert.Equal(ControlApplyResult.AlreadyPresent, await controls.ApplyControlAsync(control, null, T0));
        Assert.Equal(ControlApplyResult.Conflict, await controls.ApplyControlAsync(control with { ChildRunId = Guid.NewGuid() }, null, T0));
        Assert.Equal(ControlApplyResult.Conflict, await controls.ApplyControlAsync(control with { ChildRunId = null }, null, T0));
        Assert.Equal(ControlApplyResult.Conflict, await controls.ApplyControlAsync(withoutChild with { ChildRunId = child }, null, T0));

        Assert.Equal(child, (await controls.GetControlAsync(control.ControlId))!.ChildRunId);
        Assert.Null((await controls.GetControlAsync(withoutChild.ControlId))!.ChildRunId);
        Assert.Equal(child, Assert.Single((await controls.ReadControlsAsync()).Active, c => c.ControlId == control.ControlId).ChildRunId);
        foreach (var stray in new[]
        {
            Control(ControlVerb.Disable, "execution", Guid.NewGuid().ToString("D")) with { ChildRunId = child },
            Control(ControlVerb.Disable, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level) with { ChildRunId = child },
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await controls.ApplyControlAsync(stray, null, T0));
            Assert.Null(await controls.GetControlAsync(stray.ControlId));
        }
        Assert.Equal(2, await controls.ReadControlEpochAsync());
    }

    /// <summary>
    /// Certifies that a lift marks the row lifted with who and when, moves the epoch, enqueues its job, and
    /// drops the row from the active read. A second lift is AlreadyLifted and an unknown id NotFound; neither
    /// moves the epoch or enqueues its job.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_ALift_MovesTheEpoch_AndOnlyOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var control = Control();
        await controls.ApplyControlAsync(control, null, T0);

        var (liftJob, repeatJob, unknownJob) = (Job(), Job(), Job());

        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(control.ControlId, "bob", liftJob, T0.AddMinutes(1)));
        Assert.Equal(ControlLiftResult.AlreadyLifted, await controls.LiftControlAsync(control.ControlId, "carol", repeatJob, T0.AddMinutes(2)));
        Assert.Equal(ControlLiftResult.NotFound, await controls.LiftControlAsync(Guid.NewGuid(), "carol", unknownJob, T0.AddMinutes(2)));

        var read = await controls.ReadControlsAsync();
        Assert.Equal(2, read.Epoch);
        Assert.Empty(read.Active);
        var lifted = (await controls.GetControlAsync(control.ControlId))!;
        Assert.Equal((T0.AddMinutes(1), "bob", 1L), (lifted.LiftedAt!.Value, lifted.LiftedBy!, lifted.Epoch));
        Assert.NotNull(await store.GetJobAsync(liftJob.JobId));
        Assert.Null(await store.GetJobAsync(repeatJob.JobId));
        Assert.Null(await store.GetJobAsync(unknownJob.JobId));
    }

    /// <summary>
    /// Certifies that a wake moves a waiting job to now, with the audit record of a reschedule by its actor, only while
    /// its control is active. A leased or absent job is NotWaiting. After the lift, or for an id with no row, the wake
    /// is ControlEnded and moves nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_AWake_MovesAWaitingJob_OnlyWhileItsControlIsActive()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var drain = Control(ControlVerb.Drain, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level);
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(drain, null, T0));
        var leased = Job();
        var woken = Job(dueTime: T0.AddDays(30));
        var later = Job(dueTime: T0.AddDays(30));
        foreach (var job in new[] { leased, woken, later })
        {
            await store.EnqueueAsync(job, T0);
        }
        Assert.Equal(leased.JobId, Assert.Single(await ClaimAsync(store, T0)).JobId);

        Assert.Equal(ControlWakeResult.Woken, await controls.WakeWhileActiveAsync(drain.ControlId, woken.JobId, "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlWakeResult.NotWaiting, await controls.WakeWhileActiveAsync(drain.ControlId, leased.JobId, "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlWakeResult.NotWaiting, await controls.WakeWhileActiveAsync(drain.ControlId, Guid.NewGuid(), "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(drain.ControlId, "bob", null, T0.AddSeconds(6)));
        Assert.Equal(ControlWakeResult.ControlEnded, await controls.WakeWhileActiveAsync(drain.ControlId, later.JobId, "sweeper", T0.AddSeconds(7)));
        Assert.Equal(ControlWakeResult.ControlEnded, await controls.WakeWhileActiveAsync(Guid.NewGuid(), later.JobId, "sweeper", T0.AddSeconds(7)));

        Assert.Equal(T0.AddSeconds(5), (await store.GetJobAsync(woken.JobId))!.DueTime);
        Assert.Equal(
            [(OperatorAction.Reschedule, "sweeper", T0.AddSeconds(5), (OperatorAuditDetail?)new RescheduleAuditDetail(T0.AddDays(30), T0.AddSeconds(5)))],
            (await store.ListAuditRecordsAsync(woken.JobId.ToString())).Select(a => (a.Action, a.Actor, a.RecordedAt, a.Detail)).ToList());
        Assert.Equal(JobState.Leased, (await store.GetJobAsync(leased.JobId))!.State);
        Assert.Equal(T0.AddDays(30), (await store.GetJobAsync(later.JobId))!.DueTime);
        Assert.Empty(await store.ListAuditRecordsAsync(later.JobId.ToString()));
    }

    /// <summary>
    /// Certifies that a cancel ends a waiting job and flags a leased one, with the audit record of a cancel by its
    /// actor, and marks a workflow so it takes no append, only while its control is active. An absent or terminal job,
    /// or an unknown workflow, is NotCancellable. After the lift, or for an id with no row, both are ControlEnded and
    /// change nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_ACancel_MarksAndCancels_OnlyWhileItsControlIsActive()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var cancel = Control(ControlVerb.Cancel, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level);
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(cancel, null, T0));
        var leased = Job();
        var waiting = Job(dueTime: T0.AddDays(30));
        var ended = Job(dueTime: T0.AddDays(30));
        var later = Job(dueTime: T0.AddDays(30));
        foreach (var job in new[] { leased, waiting, ended, later })
        {
            await store.EnqueueAsync(job, T0);
        }
        Assert.Equal(leased.JobId, Assert.Single(await ClaimAsync(store, T0)).JobId);
        Assert.Equal(CancelResult.CancelledImmediately, await store.CancelJobAsync(ended.JobId, "bob", T0));
        var marked = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(marked, [WorkflowMember()]), T0));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(other, [WorkflowMember()]), T0));

        Assert.Equal(ControlCancelResult.Cancelled, await controls.CancelJobWhileActiveAsync(cancel.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlCancelResult.Cancelled, await controls.CancelJobWhileActiveAsync(cancel.ControlId, leased.JobId, "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlCancelResult.NotCancellable, await controls.CancelJobWhileActiveAsync(cancel.ControlId, ended.JobId, "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlCancelResult.NotCancellable, await controls.CancelJobWhileActiveAsync(cancel.ControlId, Guid.NewGuid(), "sweeper", T0.AddSeconds(5)));
        Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(5)));
        Assert.Equal(ControlCancelResult.NotCancellable, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, Guid.NewGuid(), T0.AddSeconds(5)));
        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(6)));
        foreach (var controlId in new[] { cancel.ControlId, Guid.NewGuid() })
        {
            Assert.Equal(ControlCancelResult.ControlEnded, await controls.CancelJobWhileActiveAsync(controlId, later.JobId, "sweeper", T0.AddSeconds(7)));
            Assert.Equal(ControlCancelResult.ControlEnded, await controls.MarkWorkflowCancelledWhileActiveAsync(controlId, other, T0.AddSeconds(7)));
        }

        Assert.Equal(JobState.Cancelled, (await store.GetJobAsync(waiting.JobId))!.State);
        Assert.Equal(
            [(OperatorAction.Cancel, "sweeper", T0.AddSeconds(5))],
            (await store.ListAuditRecordsAsync(waiting.JobId.ToString())).Select(a => (a.Action, a.Actor, a.RecordedAt)).ToList());
        var flagged = (await store.GetJobAsync(leased.JobId))!;
        Assert.Equal((JobState.Leased, true), (flagged.State, flagged.CancelRequested));
        Assert.Equal(
            WorkflowEnqueueResult.WorkflowCancelled,
            await store.EnqueueWorkflowAsync(Workflow(marked, [WorkflowMember()], isAppend: true), T0.AddSeconds(8)));
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(later.JobId))!.State);
        Assert.Empty(await store.ListAuditRecordsAsync(later.JobId.ToString()));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(other, [WorkflowMember()], isAppend: true), T0.AddSeconds(8)));
    }

    /// <summary>
    /// Certifies that a workflow marked while its control was active still reads as Cancelled after the lift, and for
    /// an id with no row, so a caller that fails after the mark and retries after the lift still cancels the
    /// workflow's live jobs. A workflow left unmarked at the lift is ControlEnded and still takes an append.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_AMarkBeforeTheLift_StillReadsAsCancelledAfterIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var cancel = Control(ControlVerb.Cancel, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level);
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(cancel, null, T0));
        var marked = Guid.NewGuid();
        var unmarked = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(marked, [WorkflowMember()]), T0));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(unmarked, [WorkflowMember()]), T0));
        Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0.AddSeconds(5)));
        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(6)));

        foreach (var controlId in new[] { cancel.ControlId, Guid.NewGuid() })
        {
            Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(controlId, marked, T0.AddSeconds(7)));
            Assert.Equal(ControlCancelResult.ControlEnded, await controls.MarkWorkflowCancelledWhileActiveAsync(controlId, unmarked, T0.AddSeconds(7)));
        }

        Assert.Equal(
            WorkflowEnqueueResult.WorkflowCancelled,
            await store.EnqueueWorkflowAsync(Workflow(marked, [WorkflowMember()], isAppend: true), T0.AddSeconds(8)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(unmarked, [WorkflowMember()], isAppend: true), T0.AddSeconds(8)));
    }

    /// <summary>
    /// Certifies that the job an apply or a lift carries is enqueued in its transaction: present after an
    /// apply, and with a caller transaction, the row, the epoch, and the jobs all commit or all roll back.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_TheApplysJob_AndTheCallersTransaction_CommitWithTheRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var direct = Job();
        await controls.ApplyControlAsync(Control(), direct, T0);
        Assert.NotNull(await store.GetJobAsync(direct.JobId));
        if (!store.SupportsTransactionalEnqueue)
        {
            return;
        }

        var rolledBack = Control();
        var (rolledBackJob, rolledBackLiftJob) = (Job(), Job());
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(rolledBack, rolledBackJob, T0, transaction));
            Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(rolledBack.ControlId, "bob", rolledBackLiftJob, T0, transaction));
            transaction.Rollback();
        }
        Assert.Null(await controls.GetControlAsync(rolledBack.ControlId));
        Assert.Null(await store.GetJobAsync(rolledBackJob.JobId));
        Assert.Null(await store.GetJobAsync(rolledBackLiftJob.JobId));
        Assert.Equal(1, await controls.ReadControlEpochAsync());

        var committed = Control();
        var (committedJob, committedLiftJob) = (Job(), Job());
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(committed, committedJob, T0, transaction));
            transaction.Commit();
        }
        Assert.NotNull(await controls.GetControlAsync(committed.ControlId));
        Assert.NotNull(await store.GetJobAsync(committedJob.JobId));
        Assert.Equal(2, await controls.ReadControlEpochAsync());

        var liftedInTransaction = (await controls.GetControlAsync(committed.ControlId))!.ControlId;
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(liftedInTransaction, "bob", committedLiftJob, T0, transaction));
            transaction.Rollback();
        }
        Assert.Null((await controls.GetControlAsync(liftedInTransaction))!.LiftedAt);
        Assert.Null(await store.GetJobAsync(committedLiftJob.JobId));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(liftedInTransaction, "bob", committedLiftJob, T0, transaction));
            transaction.Commit();
        }
        Assert.NotNull((await controls.GetControlAsync(liftedInTransaction))!.LiftedAt);
        Assert.NotNull(await store.GetJobAsync(committedLiftJob.JobId));
        Assert.Equal(3, await controls.ReadControlEpochAsync());
    }

    /// <summary>
    /// Certifies that control rows outlive the runs they name: a purge never deletes one. The cleanup then
    /// deletes exactly the run rows whose run has no <see cref="RunAttribute.RunKey"/> index row left and the
    /// execution rows that name no run and whose job is gone, and keeps the rows of live runs and every row at a
    /// wider scope. A run is found by its index row, never by a workflow id, so a run whose workflow has another id
    /// keeps its rows.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_RowsOutliveTheirRun_UntilTheCleanupDeletesTheOrphans()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var index = Assert.IsAssignableFrom<IRunIndexStore>(store);
        var (liveRun, goneRun) = (Guid.NewGuid(), Guid.NewGuid());
        var liveSlot = WorkflowMember(dueTime: T0.AddDays(10));
        var goneSlot = WorkflowMember();
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [liveSlot]), T0, BlobAddress(30), BlobContent(4), [new(RunAttribute.RunKey, liveRun.ToString("D"))]));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [goneSlot]), T0, BlobAddress(31), BlobContent(4), [new(RunAttribute.RunKey, goneRun.ToString("D"))]));
        var orphans = new[]
        {
            Control(ControlVerb.Drain, "run", goneRun.ToString("D"), ControlScopeKind.Level),
            Control(ControlVerb.Cancel, "execution", goneSlot.JobId.ToString("D"), ControlScopeKind.Level),
        };
        var kept = new[]
        {
            Control(ControlVerb.Drain, "run", liveRun.ToString("D"), ControlScopeKind.Level),
            Control(ControlVerb.Cancel, "execution", liveSlot.JobId.ToString("D"), ControlScopeKind.Level),
            Control(ControlVerb.Disable, "deployment", goneRun.ToString("D"), ControlScopeKind.Level),
            Control(ControlVerb.Disable, "run", goneRun.ToString("D")),
        };
        foreach (var control in orphans.Concat(kept))
        {
            await controls.ApplyControlAsync(control, null, T0);
        }
        var goneLeased = Assert.Single(await ClaimAsync(store, T0));
        await SucceedAsync(store, goneLeased, T0);

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 32));
        Assert.Equal(6, (await controls.ReadControlsAsync()).Active.Count);

        Assert.Equal(2, await controls.DeleteOrphanedControlsAsync());
        Assert.Equal(
            kept.Select(c => c.ControlId).Order(),
            (await controls.ReadControlsAsync()).Active.Select(c => c.ControlId).Order());
        Assert.Equal(0, await controls.DeleteOrphanedControlsAsync());
        Assert.Equal(6, await controls.ReadControlEpochAsync());
    }

    /// <summary>
    /// Certifies that the cleanup keeps an execution row whose job does not exist yet while the run it names is
    /// indexed, since a run can name an execution before it creates the job, and deletes it once that run's index
    /// row is gone. A jobless execution row that names a run with no index row, or names no run, is an orphan.
    /// </summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_TheCleanup_KeepsAnExecutionRowOfAnIndexedRun_BeforeItsJobExists()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var index = Assert.IsAssignableFrom<IRunIndexStore>(store);
        var run = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(Guid.NewGuid(), [WorkflowMember()]), T0, BlobAddress(32), BlobContent(4), [new(RunAttribute.RunKey, run.ToString("D"))]));
        NewControl Jobless(Guid? runId) => Control(ControlVerb.Cancel, "execution", Guid.NewGuid().ToString("D"), ControlScopeKind.Level) with { RunId = runId };
        var kept = Jobless(run);
        foreach (var control in new[] { kept, Jobless(Guid.NewGuid()), Jobless(null) })
        {
            await controls.ApplyControlAsync(control, null, T0);
        }

        Assert.Equal(2, await controls.DeleteOrphanedControlsAsync());
        Assert.Equal(kept.ControlId, Assert.Single((await controls.ReadControlsAsync()).Active).ControlId);

        var leased = Assert.Single(await ClaimAsync(store, T0));
        await SucceedAsync(store, leased, T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 32));
        Assert.Equal(1, await controls.DeleteOrphanedControlsAsync());
        Assert.Empty((await controls.ReadControlsAsync()).Active);
        Assert.Equal(3, await controls.ReadControlEpochAsync());
    }

    /// <summary>Certifies that concurrent applies each move the epoch by one: every row gets its own epoch, and none is lost.</summary>
    [Fact]
    public async Task Clause_5_18_AgentControls_ConcurrentApplies_EachGetTheirOwnEpoch()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        const int writers = 16;

        await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(async () =>
            await controls.ApplyControlAsync(Control(scopeValue: $"tenant-{i}"), null, T0))));

        var read = await controls.ReadControlsAsync();
        Assert.Equal(writers, read.Epoch);
        Assert.Equal(Enumerable.Range(1, writers).Select(e => (long)e), read.Active.Select(c => c.Epoch).Order());
    }
}
