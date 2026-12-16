using System.Data.Common;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IAgentControlStore
{
    // Control rows by id, kept apart from the workflows: deleting a workflow never deletes them.
    private readonly Dictionary<Guid, ControlRow> _controls = [];
    private long _controlEpoch;

    /// <inheritdoc/>
    public ValueTask<ControlApplyResult> ApplyControlAsync(
        NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(control);
        if ((control.RunId ?? control.ChildRunId) is not null && control is not { ScopeKind: ControlScopeKind.Level, ScopeKey: "execution" })
        {
            throw new ArgumentException(
                $"Control {control.ControlId} names {(control.RunId is null ? "a child run" : "a run")}, and only a control at the execution level may: its scope is {control.ScopeKey}.",
                nameof(control));
        }
        RequireWritable(ControlChangeRecords.Of(Applied(control, now, epoch: 0), 0));
        if (AuditHoldOf(control) is { } hold)
        {
            RequireWritable(hold);
        }
        if (transaction is not null)
        {
            var memoryTransaction = Enlist(transaction);
            lock (_gate)
            {
                var result = PlanApplyLocked(control, memoryTransaction.PendingControls);
                if (result == ControlApplyResult.Applied)
                {
                    if (job is not null)
                    {
                        var enqueued = ValidateLocked(job, id => _jobs.ContainsKey(id) || memoryTransaction.HasPending(id));
                        if (enqueued != EnqueueResult.Ok)
                        {
                            throw new InvalidOperationException($"The job {job.JobId} of control {control.ControlId} cannot be enqueued: {enqueued}.");
                        }
                        memoryTransaction.AddPending(job, now);
                    }
                    memoryTransaction.AddPendingControl(new PendingControl.Apply(control, now));
                }
                return ValueTask.FromResult(result);
            }
        }

        lock (_gate)
        {
            var result = PlanApplyLocked(control, []);
            if (result != ControlApplyResult.Applied)
            {
                return ValueTask.FromResult(result);
            }
            if (job is not null)
            {
                var enqueued = EnqueueLocked(job, now);
                if (enqueued != EnqueueResult.Ok)
                {
                    throw new InvalidOperationException($"The job {job.JobId} of control {control.ControlId} cannot be enqueued: {enqueued}.");
                }
            }
            ApplyControlLocked(control, now);
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlLiftResult> LiftControlAsync(
        Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor, $"the lift of control {controlId}");
        if (transaction is not null)
        {
            var memoryTransaction = Enlist(transaction);
            lock (_gate)
            {
                var result = PlanLiftLocked(controlId, memoryTransaction.PendingControls);
                if (result == ControlLiftResult.Lifted)
                {
                    if (job is not null)
                    {
                        var enqueued = ValidateLocked(job, id => _jobs.ContainsKey(id) || memoryTransaction.HasPending(id));
                        if (enqueued != EnqueueResult.Ok)
                        {
                            throw new InvalidOperationException($"The job {job.JobId} of the lift of control {controlId} cannot be enqueued: {enqueued}.");
                        }
                        memoryTransaction.AddPending(job, now);
                    }
                    memoryTransaction.AddPendingControl(new PendingControl.Lift(controlId, actor, now));
                }
                return ValueTask.FromResult(result);
            }
        }

        lock (_gate)
        {
            var result = PlanLiftLocked(controlId, []);
            if (result != ControlLiftResult.Lifted)
            {
                return ValueTask.FromResult(result);
            }
            if (job is not null)
            {
                var enqueued = EnqueueLocked(job, now);
                if (enqueued != EnqueueResult.Ok)
                {
                    throw new InvalidOperationException($"The job {job.JobId} of the lift of control {controlId} cannot be enqueued: {enqueued}.");
                }
            }
            LiftControlLocked(controlId, actor, now);
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_controls.GetValueOrDefault(controlId) is not { LiftedAt: null })
            {
                return ValueTask.FromResult(ControlWakeResult.ControlEnded);
            }
            if (!_jobs.TryGetValue(jobId, out var job) || !IsReschedulable(job.State))
            {
                return ValueTask.FromResult(ControlWakeResult.NotWaiting);
            }
            RescheduleLocked(jobId, now, actor, now);
            return ValueTask.FromResult(ControlWakeResult.Woken);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
        Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_cancelledWorkflows.Contains(workflowId))
            {
                return ValueTask.FromResult(ControlCancelResult.Cancelled);
            }
            if (_controls.GetValueOrDefault(controlId) is not { LiftedAt: null })
            {
                return ValueTask.FromResult(ControlCancelResult.ControlEnded);
            }
            if (!_workflows.ContainsKey(workflowId))
            {
                return ValueTask.FromResult(ControlCancelResult.NotCancellable);
            }
            _cancelledWorkflows.Add(workflowId);
            return ValueTask.FromResult(ControlCancelResult.Cancelled);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_controls.GetValueOrDefault(controlId) is not { LiftedAt: null })
            {
                return ValueTask.FromResult(ControlCancelResult.ControlEnded);
            }
            return ValueTask.FromResult(
                CancelJobLocked(jobId, actor, now) == CancelResult.NotCancellable ? ControlCancelResult.NotCancellable : ControlCancelResult.Cancelled);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(new ControlSet(_controlEpoch, [.. _controls.Values.Where(c => c.LiftedAt is null)]));
        }
    }

    /// <inheritdoc/>
    public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_controlEpoch);
        }
    }

    /// <inheritdoc/>
    public ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_controls.GetValueOrDefault(controlId));
        }
    }

    /// <inheritdoc/>
    public ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var orphaned = _controls.Values
                .Where(c => c.ScopeKind == ControlScopeKind.Level && (c.ScopeKey, Guid.TryParse(c.ScopeValue, out var id)) switch
                {
                    ("run", true) => !_runIndex.ContainsKey((RunAttribute.RunKey, c.ScopeValue)),
                    ("execution", true) => !_jobs.ContainsKey(id)
                        && !(c.RunId is { } run && _runIndex.ContainsKey((RunAttribute.RunKey, run.ToString("D")))),
                    _ => false,
                } && !(_governanceHolds.TryGetValue(c.ControlId, out var hold) && hold.ReleasedAt is null))
                .Select(c => c.ControlId)
                .ToList();
            foreach (var id in orphaned)
            {
                _controls.Remove(id);
            }
            return ValueTask.FromResult(orphaned.Count);
        }
    }

    private InMemoryTransaction Enlist(DbTransaction transaction)
        => transaction is InMemoryTransaction memoryTransaction && memoryTransaction.Store == this
            ? memoryTransaction
            : throw new ArgumentException(
                "The In-Memory Store only enlists in transactions created by its own BeginTransaction().", nameof(transaction));

    private ControlApplyResult PlanApplyLocked(NewControl control, IReadOnlyList<PendingControl> buffered)
    {
        var existing = _controls.TryGetValue(control.ControlId, out var row)
            ? Unapplied(row)
            : buffered.OfType<PendingControl.Apply>().FirstOrDefault(a => a.Control.ControlId == control.ControlId)?.Control;
        return existing is null ? ControlApplyResult.Applied
            : existing == control ? ControlApplyResult.AlreadyPresent
            : ControlApplyResult.Conflict;
    }

    private ControlLiftResult PlanLiftLocked(Guid controlId, IReadOnlyList<PendingControl> buffered)
    {
        if (buffered.OfType<PendingControl.Lift>().Any(l => l.ControlId == controlId))
        {
            return ControlLiftResult.AlreadyLifted;
        }
        return _controls.TryGetValue(controlId, out var row) ? row.LiftedAt is null ? ControlLiftResult.Lifted : ControlLiftResult.AlreadyLifted
            : buffered.OfType<PendingControl.Apply>().Any(a => a.Control.ControlId == controlId) ? ControlLiftResult.Lifted
            : ControlLiftResult.NotFound;
    }

    /// <summary>Fails the commit when a buffered control write no longer holds. The caller must hold the gate.</summary>
    private void ValidatePendingControlsLocked(IReadOnlyList<PendingControl> pending)
    {
        for (var i = 0; i < pending.Count; i++)
        {
            var preceding = pending.Take(i).ToList();
            var holds = pending[i] switch
            {
                PendingControl.Apply apply => PlanApplyLocked(apply.Control, preceding) == ControlApplyResult.Applied,
                PendingControl.Lift lift => PlanLiftLocked(lift.ControlId, preceding) == ControlLiftResult.Lifted,
                _ => false,
            };
            if (!holds)
            {
                throw new InvalidOperationException($"Transactional control commit failed: {pending[i]} no longer applies.");
            }
        }
    }

    private void ApplyPendingControlLocked(PendingControl pending)
    {
        switch (pending)
        {
            case PendingControl.Apply apply:
                ApplyControlLocked(apply.Control, apply.Now);
                break;
            case PendingControl.Lift lift:
                LiftControlLocked(lift.ControlId, lift.Actor, lift.Now);
                break;
        }
    }

    private void ApplyControlLocked(NewControl control, DateTimeOffset now)
    {
        var row = Applied(control, now, ++_controlEpoch);
        _controls.Add(control.ControlId, row);
        AppendGovernanceRecordLocked(ControlChangeRecords.Of(row, row.Epoch), now);
        if (AuditHoldOf(control) is { } hold)
        {
            PlaceGovernanceHoldLocked(hold, now);
        }
    }

    private static GovernanceHold? AuditHoldOf(NewControl control)
        => control.AuditHold is { } scope
            ? new GovernanceHold { HoldId = control.ControlId, Scope = scope, Actor = control.Actor, Reason = control.Reason }
            : null;

    private void LiftControlLocked(Guid controlId, string actor, DateTimeOffset now)
    {
        var row = _controls[controlId] = _controls[controlId] with { LiftedAt = now, LiftedBy = actor };
        AppendGovernanceRecordLocked(ControlChangeRecords.Of(row, ++_controlEpoch, actor), now);
        if (row.AuditHold is not null)
        {
            ReleaseGovernanceHoldLocked(controlId, actor, now);
        }
    }

    private static ControlRow Applied(NewControl control, DateTimeOffset now, long epoch) => new()
    {
        ControlId = control.ControlId,
        ScopeKind = control.ScopeKind,
        ScopeKey = control.ScopeKey,
        ScopeValue = control.ScopeValue,
        Verb = control.Verb,
        Capability = control.Capability,
        Actor = control.Actor,
        Reason = control.Reason,
        CreatedAt = now,
        Epoch = epoch,
        AuditHold = control.AuditHold,
        RunId = control.RunId,
        ChildRunId = control.ChildRunId,
    };

    private static NewControl Unapplied(ControlRow row) => new()
    {
        ControlId = row.ControlId,
        ScopeKind = row.ScopeKind,
        ScopeKey = row.ScopeKey,
        ScopeValue = row.ScopeValue,
        Verb = row.Verb,
        Capability = row.Capability,
        Actor = row.Actor,
        Reason = row.Reason,
        AuditHold = row.AuditHold,
        RunId = row.RunId,
        ChildRunId = row.ChildRunId,
    };
}
