using System.Data.Common;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IAgentControlStore
{
    private const string ControlColumns =
        "c.control_id, c.scope_kind, c.scope_key, c.scope_value, c.verb, c.capability, c.actor, c.reason, "
        + "c.audit_hold_kind, c.audit_hold_key, c.audit_hold_value, c.run_id, c.created_at, c.epoch, c.lifted_at, c.lifted_by, c.child_run_id";

    /// <inheritdoc/>
    public async ValueTask<ControlApplyResult> ApplyControlAsync(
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
        return await InControlTransactionAsync(
            transaction, job, now, $"control {control.ControlId}",
            (connection, ownOrCaller) => ApplyControlCoreAsync(connection, ownOrCaller, control, now, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(ControlApplyResult Result, bool Wrote)> ApplyControlCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, NewControl control, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await ReadControlAsync(connection, transaction, control.ControlId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return (Unapplied(existing) == control ? ControlApplyResult.AlreadyPresent : ControlApplyResult.Conflict, false);
        }
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using (var insert = Cmd(
            """
            INSERT INTO backwave_agent_controls
                (control_id, scope_kind, scope_key, scope_value, scope_id, verb, capability, actor, reason,
                 audit_hold_kind, audit_hold_key, audit_hold_value, run_id, child_run_id, created_at, epoch)
            VALUES ($controlId, $scopeKind, $scopeKey, $scopeValue, $scopeId, $verb, $capability, $actor, $reason,
                    $auditHoldKind, $auditHoldKey, $auditHoldValue, $runId, $childRunId, $createdAt, $epoch)
            """,
            connection, transaction))
        {
            (int? Kind, string? Key, string? Value) hold = control.AuditHold is { } scope ? HoldScopeColumns(scope) : (null, null, null);
            Guid? scopeId = control.ScopeKind == ControlScopeKind.Level && Guid.TryParse(control.ScopeValue, out var id) ? id : null;
            insert.Parameters.AddWithValue("$controlId", SqliteValueCodec.ToText(control.ControlId));
            insert.Parameters.AddWithValue("$scopeKind", (int)control.ScopeKind);
            insert.Parameters.AddWithValue("$scopeKey", control.ScopeKey);
            insert.Parameters.AddWithValue("$scopeValue", control.ScopeValue);
            insert.Parameters.AddWithValue("$scopeId", IdOrNull(scopeId));
            insert.Parameters.AddWithValue("$verb", (int)control.Verb);
            insert.Parameters.AddWithValue("$capability", (object?)control.Capability ?? DBNull.Value);
            insert.Parameters.AddWithValue("$actor", control.Actor);
            insert.Parameters.AddWithValue("$reason", control.Reason);
            insert.Parameters.AddWithValue("$auditHoldKind", (object?)hold.Kind ?? DBNull.Value);
            insert.Parameters.AddWithValue("$auditHoldKey", (object?)hold.Key ?? DBNull.Value);
            insert.Parameters.AddWithValue("$auditHoldValue", (object?)hold.Value ?? DBNull.Value);
            insert.Parameters.AddWithValue("$runId", IdOrNull(control.RunId));
            insert.Parameters.AddWithValue("$childRunId", IdOrNull(control.ChildRunId));
            insert.Parameters.AddWithValue("$createdAt", SqliteValueCodec.ToTicks(now));
            insert.Parameters.AddWithValue("$epoch", epoch);
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await InsertGovernanceRecordsAsync(
            connection, transaction, [ControlChangeRecords.Of(Applied(control, now, epoch), epoch)], now, cancellationToken)
            .ConfigureAwait(false);
        if (AuditHoldOf(control) is { } auditHold)
        {
            await TryPlaceHoldAsync(connection, transaction, auditHold, now, cancellationToken).ConfigureAwait(false);
        }
        return (ControlApplyResult.Applied, true);
    }

    /// <inheritdoc/>
    public async ValueTask<ControlLiftResult> LiftControlAsync(
        Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor, $"the lift of control {controlId}");
        return await InControlTransactionAsync(
            transaction, job, now, $"the lift of control {controlId}",
            (connection, ownOrCaller) => LiftControlCoreAsync(connection, ownOrCaller, controlId, actor, now, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(ControlLiftResult Result, bool Wrote)> LiftControlCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid controlId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var row = await ReadControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return (ControlLiftResult.NotFound, false);
        }
        if (row.LiftedAt is not null)
        {
            return (ControlLiftResult.AlreadyLifted, false);
        }
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using (var lift = Cmd(
            "UPDATE backwave_agent_controls SET lifted_at = $now, lifted_by = $actor WHERE control_id = $controlId",
            connection, transaction))
        {
            lift.Parameters.AddWithValue("$controlId", SqliteValueCodec.ToText(controlId));
            lift.Parameters.AddWithValue("$actor", actor);
            lift.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
            await lift.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        var lifted = row with { LiftedAt = now, LiftedBy = actor };
        await InsertGovernanceRecordsAsync(
            connection, transaction, [ControlChangeRecords.Of(lifted, epoch, actor)], now, cancellationToken).ConfigureAwait(false);
        if (lifted.AuditHold is not null)
        {
            await ReleaseHoldAsync(connection, transaction, controlId, actor, now, cancellationToken).ConfigureAwait(false);
        }
        return (ControlLiftResult.Lifted, true);
    }

    /// <inheritdoc/>
    public async ValueTask<ControlWakeResult> WakeWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        if (!await IsControlActiveAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlWakeResult.ControlEnded;
        }
        var (moved, hintQueue) = await RescheduleCoreAsync(connection, transaction, jobId, now, actor, now, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (hintQueue is not null)
        {
            _hintHub?.Publish(hintQueue);
        }
        return moved == RescheduleResult.Rescheduled ? ControlWakeResult.Woken : ControlWakeResult.NotWaiting;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
        Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        if (!await IsControlActiveAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return await WorkflowAlreadyMarkedCancelledAsync(connection, transaction, workflowId, cancellationToken).ConfigureAwait(false)
                ? ControlCancelResult.Cancelled
                : ControlCancelResult.ControlEnded;
        }
        var marked = await MarkWorkflowCancelledCoreAsync(connection, transaction, workflowId, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return marked ? ControlCancelResult.Cancelled : ControlCancelResult.NotCancellable;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        if (!await IsControlActiveAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlCancelResult.ControlEnded;
        }
        var cancelled = await CancelCoreAsync(connection, transaction, jobId, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return cancelled == CancelResult.NotCancellable ? ControlCancelResult.NotCancellable : ControlCancelResult.Cancelled;
    }

    private async ValueTask<bool> WorkflowAlreadyMarkedCancelledAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var marked = Cmd(
            "SELECT 1 FROM backwave_workflows WHERE workflow_id = $id AND cancelled_at IS NOT NULL", connection, transaction);
        marked.Parameters.AddWithValue("$id", SqliteValueCodec.ToText(workflowId));
        return await marked.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async ValueTask<bool> IsControlActiveAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var active = Cmd(
            "SELECT 1 FROM backwave_agent_controls WHERE control_id = $controlId AND lifted_at IS NULL", connection, transaction);
        active.Parameters.AddWithValue("$controlId", SqliteValueCodec.ToText(controlId));
        return await active.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        const string EpochAndActiveControlsInOneSnapshot =
            $"""
            SELECT e.epoch, {ControlColumns}
            FROM backwave_agent_control_epoch e LEFT JOIN backwave_agent_controls c ON c.lifted_at IS NULL
            """;
        await using var command = Cmd(EpochAndActiveControlsInOneSnapshot, connection);
        long epoch = 0;
        var active = new List<ControlRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            epoch = reader.GetInt64(0);
            if (!reader.IsDBNull(1))
            {
                active.Add(ReadControl(reader, first: 1));
            }
        }
        return new ControlSet(epoch, active);
    }

    /// <inheritdoc/>
    public async ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd("SELECT epoch FROM backwave_agent_control_epoch", connection);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadControlAsync(connection, transaction: null, controlId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginWriteCancellable(cancellationToken);
        await using var command = Cmd(
            """
            DELETE FROM backwave_agent_controls
            WHERE scope_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM backwave_agent_audit_holds h
                              WHERE h.hold_id = backwave_agent_controls.control_id AND h.released_at IS NULL)
              AND CASE scope_key
                  WHEN 'run' THEN NOT EXISTS (
                      SELECT 1 FROM backwave_agent_run_attributes a
                      WHERE a.key = $runKey AND a.value = backwave_agent_controls.scope_value)
                  WHEN 'execution' THEN NOT EXISTS (
                      SELECT 1 FROM backwave_jobs j WHERE j.job_id = backwave_agent_controls.scope_id)
                      AND (backwave_agent_controls.run_id IS NULL OR NOT EXISTS (
                          SELECT 1 FROM backwave_agent_run_attributes a
                          WHERE a.key = $runKey AND a.value = backwave_agent_controls.run_id))
                  ELSE 0
              END
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$runKey", RunAttribute.RunKey);
        var deleted = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    private async ValueTask<T> InControlTransactionAsync<T>(
        DbTransaction? transaction, NewJob? job, DateTimeOffset now, string owner,
        Func<SqliteConnection, SqliteTransaction, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        job = job?.WithDistinctParents();
        return await InWriteTransactionAsync(
            transaction,
            async (connection, ownOrCaller, hintQueues) =>
            {
                var (result, wrote) = await write(connection, ownOrCaller).ConfigureAwait(false);
                if (wrote && job is not null)
                {
                    var (enqueued, hintQueue) = await EnqueueCoreAsync(connection, ownOrCaller, job, now, cancellationToken)
                        .ConfigureAwait(false);
                    if (enqueued != EnqueueResult.Ok)
                    {
                        throw new InvalidOperationException($"The job {job.JobId} of {owner} cannot be enqueued: {enqueued}.");
                    }
                    if (hintQueue is not null)
                    {
                        hintQueues.Add(hintQueue);
                    }
                }
                return (result, wrote);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<long> MoveControlEpochAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "UPDATE backwave_agent_control_epoch SET epoch = epoch + 1 RETURNING epoch", connection, transaction);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private async ValueTask<ControlRow?> ReadControlAsync(
        SqliteConnection connection, SqliteTransaction? transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {ControlColumns} FROM backwave_agent_controls c WHERE c.control_id = $controlId", connection, transaction);
        command.Parameters.AddWithValue("$controlId", SqliteValueCodec.ToText(controlId));
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadControl(reader, first: 0) : null;
    }

    private static ControlRow ReadControl(SqliteDataReader reader, int first)
    {
        Guid? Id(int ordinal) => reader.IsDBNull(ordinal) ? null : SqliteValueCodec.ToGuid(reader.GetString(ordinal));
        return new()
        {
            ControlId = SqliteValueCodec.ToGuid(reader.GetString(first)),
            ScopeKind = SqliteValueCodec.ToEnum<ControlScopeKind>(reader.GetInt64(first + 1)),
            ScopeKey = reader.GetString(first + 2),
            ScopeValue = reader.GetString(first + 3),
            Verb = SqliteValueCodec.ToEnum<ControlVerb>(reader.GetInt64(first + 4)),
            Capability = reader.IsDBNull(first + 5) ? null : reader.GetString(first + 5),
            Actor = reader.GetString(first + 6),
            Reason = reader.GetString(first + 7),
            AuditHold = reader.IsDBNull(first + 8) ? null : ReadHoldScope(reader, first + 8),
            RunId = Id(first + 11),
            CreatedAt = SqliteValueCodec.FromTicks(reader.GetInt64(first + 12)),
            Epoch = reader.GetInt64(first + 13),
            LiftedAt = reader.IsDBNull(first + 14) ? null : SqliteValueCodec.FromTicks(reader.GetInt64(first + 14)),
            LiftedBy = reader.IsDBNull(first + 15) ? null : reader.GetString(first + 15),
            ChildRunId = Id(first + 16),
        };
    }

    private static GovernanceHold? AuditHoldOf(NewControl control)
        => control.AuditHold is { } scope
            ? new GovernanceHold { HoldId = control.ControlId, Scope = scope, Actor = control.Actor, Reason = control.Reason }
            : null;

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
