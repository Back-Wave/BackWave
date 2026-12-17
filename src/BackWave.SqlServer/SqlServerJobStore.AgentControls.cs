using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IAgentControlStore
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

    // The change record bounds the scope, the capability, and the actor, so each fits its sized bind.
    private async ValueTask<(ControlApplyResult Result, bool Keep)> ApplyControlCoreAsync(
        SqlConnection connection, SqlTransaction transaction, NewControl control, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var inserted = true;
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.agent_controls
                (control_id, scope_kind, scope_key, scope_value, scope_id, verb, capability, actor, reason,
                 audit_hold_kind, audit_hold_key, audit_hold_value, run_id, child_run_id, created_at, epoch)
            VALUES (@controlId, @scopeKind, @scopeKey, @scopeValue, @scopeId, @verb, @capability, @actor, @reason,
                    @auditHoldKind, @auditHoldKey, @auditHoldValue, @runId, @childRunId, @createdAt, @epoch)
            """,
            connection, transaction))
        {
            (int? Kind, string? Key, string? Value) hold = control.AuditHold is { } scope ? HoldScopeColumns(scope) : (null, null, null);
            Guid? scopeId = control.ScopeKind == ControlScopeKind.Level && Guid.TryParse(control.ScopeValue, out var id) ? id : null;
            var parameters = insert.Parameters;
            parameters.Add("controlId", SqlDbType.UniqueIdentifier).Value = control.ControlId;
            parameters.Add("scopeKind", SqlDbType.Int).Value = (int)control.ScopeKind;
            parameters.Add("scopeKey", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = control.ScopeKey;
            parameters.Add("scopeValue", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = control.ScopeValue;
            parameters.Add("scopeId", SqlDbType.UniqueIdentifier).Value = (object?)scopeId ?? DBNull.Value;
            parameters.Add("verb", SqlDbType.Int).Value = (int)control.Verb;
            parameters.Add("capability", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = (object?)control.Capability ?? DBNull.Value;
            parameters.Add("actor", SqlDbType.NVarChar, -1).Value = control.Actor;
            parameters.Add("reason", SqlDbType.NVarChar, -1).Value = control.Reason;
            parameters.Add("auditHoldKind", SqlDbType.Int).Value = (object?)hold.Kind ?? DBNull.Value;
            parameters.Add("auditHoldKey", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = (object?)hold.Key ?? DBNull.Value;
            parameters.Add("auditHoldValue", SqlDbType.NVarChar, RunAttribute.MaxValueLength).Value = (object?)hold.Value ?? DBNull.Value;
            parameters.Add("runId", SqlDbType.UniqueIdentifier).Value = (object?)control.RunId ?? DBNull.Value;
            parameters.Add("childRunId", SqlDbType.UniqueIdentifier).Value = (object?)control.ChildRunId ?? DBNull.Value;
            parameters.Add("createdAt", SqlDbType.BigInt).Value = now.UtcTicks;
            parameters.Add("epoch", SqlDbType.BigInt).Value = epoch;
            try
            {
                await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException exception) when (IsDuplicate(exception))
            {
                inserted = false;
            }
        }
        if (inserted)
        {
            await InsertGovernanceRecordsAsync(
                connection, transaction, [ControlChangeRecords.Of(Applied(control, now, epoch), epoch)], now, cancellationToken)
                .ConfigureAwait(false);
            if (AuditHoldOf(control) is { } auditHold)
            {
                await TryPlaceHoldAsync(connection, transaction, auditHold, now, cancellationToken).ConfigureAwait(false);
            }
            return (ControlApplyResult.Applied, true);
        }
        var existing = await ReadControlAsync(connection, transaction, control.ControlId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Control {control.ControlId} conflicted on insert but has no row.");
        return (Unapplied(existing) == control ? ControlApplyResult.AlreadyPresent : ControlApplyResult.Conflict, false);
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

    // The UPDATE locks the control row after the epoch row, so a lift waits for a wake, a mark, or a cancel that
    // holds the control row, and one that comes later waits for the lift and then finds the row lifted.
    private async ValueTask<(ControlLiftResult Result, bool Keep)> LiftControlCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid controlId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using (var lift = Cmd(
            """
            DECLARE @lifted int;
            UPDATE backwave.agent_controls SET lifted_at = @now, lifted_by = @actor
            WHERE control_id = @controlId AND lifted_at IS NULL;
            SET @lifted = @@ROWCOUNT;
            SELECT @lifted, CASE WHEN EXISTS (SELECT 1 FROM backwave.agent_controls WHERE control_id = @controlId) THEN 1 ELSE 0 END;
            """,
            connection, transaction))
        {
            lift.Parameters.Add("now", SqlDbType.BigInt).Value = now.UtcTicks;
            lift.Parameters.Add("actor", SqlDbType.NVarChar, -1).Value = actor;
            lift.Parameters.Add("controlId", SqlDbType.UniqueIdentifier).Value = controlId;
            await using var reader = await lift.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
            if (reader.GetInt32(0) == 0)
            {
                return (reader.GetInt32(1) == 1 ? ControlLiftResult.AlreadyLifted : ControlLiftResult.NotFound, false);
            }
        }
        var row = await ReadControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Control {controlId} was lifted but has no row.");
        await InsertGovernanceRecordsAsync(
            connection, transaction, [ControlChangeRecords.Of(row, epoch, actor)], now, cancellationToken).ConfigureAwait(false);
        if (row.AuditHold is not null)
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
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlWakeResult.ControlEnded;
        }
        var moved = await RescheduleCoreAsync(connection, transaction, jobId, now, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return moved == RescheduleResult.Rescheduled ? ControlWakeResult.Woken : ControlWakeResult.NotWaiting;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
        Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            // A mark is never undone, and the lift waited for every mark of the control that passed the check, so
            // a plain read, which sees every commit made before it starts, sees each of them.
            await using var alreadyMarked = Cmd(
                "SELECT 1 FROM backwave.workflows WHERE workflow_id = @id AND cancelled_at IS NOT NULL", connection, transaction);
            alreadyMarked.Parameters.Add("id", SqlDbType.UniqueIdentifier).Value = workflowId;
            return await alreadyMarked.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is null
                ? ControlCancelResult.ControlEnded
                : ControlCancelResult.Cancelled;
        }
        int marked;
        await using (var command = Cmd(
            "UPDATE backwave.workflows SET cancelled_at = COALESCE(cancelled_at, @now) WHERE workflow_id = @id",
            connection, transaction))
        {
            command.Parameters.Add("now", SqlDbType.DateTimeOffset).Value = now;
            command.Parameters.Add("id", SqlDbType.UniqueIdentifier).Value = workflowId;
            marked = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return marked == 1 ? ControlCancelResult.Cancelled : ControlCancelResult.NotCancellable;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlCancelResult.ControlEnded;
        }
        var cancelled = await CancelCoreAsync(connection, transaction, jobId, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return cancelled == CancelResult.NotCancellable ? ControlCancelResult.NotCancellable : ControlCancelResult.Cancelled;
    }

    // Reads the control row with the active filter under a shared lock held to the commit. A lift in flight holds the
    // row's exclusive lock, so this waits for it and then reads the row lifted; a lift that starts later waits for
    // this commit. It is the first lock of its transaction, so a call that waits for it, also behind a lift that
    // waits for the row, holds nothing another call waits for. Wakes, marks, and cancels under one control share it.
    private async ValueTask<bool> LockActiveControlAsync(
        SqlConnection connection, SqlTransaction transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var active = Cmd(
            "SELECT 1 FROM backwave.agent_controls WITH (REPEATABLEREAD, ROWLOCK) WHERE control_id = @controlId AND lifted_at IS NULL",
            connection, transaction);
        active.Parameters.Add("controlId", SqlDbType.UniqueIdentifier).Value = controlId;
        return await active.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // One statement, so the epoch and the rows come from one snapshot.
        await using var command = Cmd(
            $"""
             SELECT e.epoch, {ControlColumns}
             FROM backwave.agent_control_epoch e LEFT JOIN backwave.agent_controls c ON c.lifted_at IS NULL
             WHERE e.id = 1
             """,
            connection);
        long epoch = 0;
        var active = new List<ControlRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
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
        await using var command = Cmd("SELECT epoch FROM backwave.agent_control_epoch WHERE id = 1", connection);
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
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Every write of a control row holds the epoch row first, so no apply or lift sees a row this deletes. An
        // update lock leaves the shared lock of a decision alone.
        await using var command = Cmd(
            $"""
             DECLARE @epoch bigint;
             SELECT @epoch = epoch FROM backwave.agent_control_epoch WITH (UPDLOCK, ROWLOCK) WHERE id = 1;
             DELETE c FROM backwave.agent_controls c
             WHERE c.scope_id IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit_holds h WHERE h.hold_id = c.control_id AND h.released_at IS NULL)
               AND (({SameText("c.scope_key", "N'run'")} AND NOT EXISTS (
                         SELECT 1 FROM backwave.agent_run_attributes a
                         WHERE {SameText("a.[key]", "@runKey")} AND {SameText("a.[value]", "c.scope_value")}))
                    OR ({SameText("c.scope_key", "N'execution'")} AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = c.scope_id)
                        AND (c.run_id IS NULL OR NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = c.run_id))));
             SELECT @@ROWCOUNT;
             """,
            connection, transaction);
        command.Parameters.Add("runKey", SqlDbType.NVarChar, RunAttribute.MaxKeyLength).Value = RunAttribute.RunKey;
        var deleted = (int)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    private ValueTask<T> InControlTransactionAsync<T>(
        DbTransaction? transaction, NewJob? job, DateTimeOffset now, string owner,
        Func<SqlConnection, SqlTransaction, ValueTask<(T Result, bool Keep)>> write,
        CancellationToken cancellationToken, Func<SqlConnection, SqlTransaction, ValueTask>? lockFirst = null)
    {
        job = job?.WithDistinctParents();
        return InWriteTransactionAsync(
            transaction, "control_write",
            async (connection, ownOrCaller) =>
            {
                var (result, keep) = await write(connection, ownOrCaller).ConfigureAwait(false);
                if (!keep || job is null)
                {
                    return (result, keep);
                }
                var enqueued = BoundsRejection(job)
                    ?? await EnqueueCoreAsync(connection, ownOrCaller, job, now, cancellationToken).ConfigureAwait(false);
                return enqueued == EnqueueResult.Ok
                    ? (result, keep)
                    : throw new InvalidOperationException($"The job {job.JobId} of {owner} cannot be enqueued: {enqueued}.");
            },
            cancellationToken, lockFirst);
    }

    // The UPDATE holds the epoch row's exclusive lock to the commit, so every apply and lift takes the next epoch in
    // turn, and it waits for the shared lock of every open decision. In a SNAPSHOT transaction it fails with 3960 when
    // the epoch moved after the snapshot.
    private async ValueTask<long> MoveControlEpochAsync(
        SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "UPDATE backwave.agent_control_epoch SET epoch = epoch + 1 OUTPUT inserted.epoch WHERE id = 1", connection, transaction);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private async ValueTask<ControlRow?> ReadControlAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {ControlColumns} FROM backwave.agent_controls c WHERE c.control_id = @controlId", connection, transaction);
        command.Parameters.Add("controlId", SqlDbType.UniqueIdentifier).Value = controlId;
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false) ? ReadControl(reader, first: 0) : null;
    }

    private static ControlRow ReadControl(SqlDataReader reader, int first) => new()
    {
        ControlId = reader.GetGuid(first),
        ScopeKind = (ControlScopeKind)reader.GetInt32(first + 1),
        ScopeKey = reader.GetString(first + 2),
        ScopeValue = reader.GetString(first + 3),
        Verb = (ControlVerb)reader.GetInt32(first + 4),
        Capability = reader.IsDBNull(first + 5) ? null : reader.GetString(first + 5),
        Actor = reader.GetString(first + 6),
        Reason = reader.GetString(first + 7),
        AuditHold = reader.IsDBNull(first + 8) ? null : ReadHoldScope(reader, first + 8),
        RunId = reader.IsDBNull(first + 11) ? null : reader.GetGuid(first + 11),
        CreatedAt = Instant(reader.GetInt64(first + 12)),
        Epoch = reader.GetInt64(first + 13),
        LiftedAt = reader.IsDBNull(first + 14) ? null : Instant(reader.GetInt64(first + 14)),
        LiftedBy = reader.IsDBNull(first + 15) ? null : reader.GetString(first + 15),
        ChildRunId = reader.IsDBNull(first + 16) ? null : reader.GetGuid(first + 16),
    };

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
