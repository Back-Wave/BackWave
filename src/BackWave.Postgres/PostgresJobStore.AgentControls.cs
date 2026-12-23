using System.Data.Common;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IAgentControlStore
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
        NpgsqlConnection connection, NpgsqlTransaction transaction, NewControl control, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.agent_controls
                (control_id, scope_kind, scope_key, scope_value, scope_id, verb, capability, actor, reason,
                 audit_hold_kind, audit_hold_key, audit_hold_value, run_id, child_run_id, created_at, epoch)
            VALUES (@controlId, @scopeKind, @scopeKey, @scopeValue, @scopeId, @verb, @capability, @actor, @reason,
                    @auditHoldKind, @auditHoldKey, @auditHoldValue, @runId, @childRunId, @createdAt, @epoch)
            ON CONFLICT (control_id) DO NOTHING
            """,
            connection, transaction))
        {
            (int? Kind, string? Key, string? Value) hold = control.AuditHold is { } scope ? HoldScopeColumns(scope) : (null, null, null);
            Guid? scopeId = control.ScopeKind == ControlScopeKind.Level && Guid.TryParse(control.ScopeValue, out var id) ? id : null;
            insert.Parameters.AddWithValue("controlId", control.ControlId);
            insert.Parameters.AddWithValue("scopeKind", (int)control.ScopeKind);
            insert.Parameters.AddWithValue("scopeKey", control.ScopeKey);
            insert.Parameters.AddWithValue("scopeValue", control.ScopeValue);
            insert.Parameters.AddWithValue("scopeId", (object?)scopeId ?? DBNull.Value);
            insert.Parameters.AddWithValue("verb", (int)control.Verb);
            insert.Parameters.AddWithValue("capability", (object?)control.Capability ?? DBNull.Value);
            insert.Parameters.AddWithValue("actor", control.Actor);
            insert.Parameters.AddWithValue("reason", control.Reason);
            insert.Parameters.AddWithValue("auditHoldKind", (object?)hold.Kind ?? DBNull.Value);
            insert.Parameters.AddWithValue("auditHoldKey", (object?)hold.Key ?? DBNull.Value);
            insert.Parameters.AddWithValue("auditHoldValue", (object?)hold.Value ?? DBNull.Value);
            insert.Parameters.AddWithValue("runId", (object?)control.RunId ?? DBNull.Value);
            insert.Parameters.AddWithValue("childRunId", (object?)control.ChildRunId ?? DBNull.Value);
            insert.Parameters.AddWithValue("createdAt", now.UtcTicks);
            insert.Parameters.AddWithValue("epoch", epoch);
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1)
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

    private async ValueTask<(ControlLiftResult Result, bool Wrote)> LiftControlCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid controlId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var epoch = await MoveControlEpochAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        ControlRow? lifted = null;
        long rows;
        await using (var lift = Cmd(
            $"""
            WITH c AS (
                UPDATE backwave.agent_controls c SET lifted_at = @now, lifted_by = @actor
                WHERE c.control_id = @controlId AND c.lifted_at IS NULL
                RETURNING c.*
            )
            SELECT (SELECT count(*) FROM backwave.agent_controls WHERE control_id = @controlId), {ControlColumns}
            FROM (SELECT 1) one LEFT JOIN c ON true
            """,
            connection, transaction))
        {
            lift.Parameters.AddWithValue("controlId", controlId);
            lift.Parameters.AddWithValue("actor", actor);
            lift.Parameters.AddWithValue("now", now.UtcTicks);
            await using var reader = await lift.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            rows = reader.GetInt64(0);
            if (!reader.IsDBNull(1))
            {
                lifted = ReadControl(reader, first: 1);
            }
        }
        if (lifted is null)
        {
            return (rows == 1 ? ControlLiftResult.AlreadyLifted : ControlLiftResult.NotFound, false);
        }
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlWakeResult.ControlEnded;
        }
        var moved = await RescheduleCoreAsync(connection, transaction, jobId, now, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return moved == RescheduleResult.Rescheduled ? ControlWakeResult.Woken : ControlWakeResult.NotWaiting;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
        Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            await using var alreadyMarked = Cmd(
                "SELECT 1 FROM backwave.workflows WHERE workflow_id = @id AND cancelled_at IS NOT NULL", connection, transaction);
            alreadyMarked.Parameters.AddWithValue("id", workflowId);
            return await alreadyMarked.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is null
                ? ControlCancelResult.ControlEnded
                : ControlCancelResult.Cancelled;
        }
        int marked;
        await using (var command = Cmd(
            "UPDATE backwave.workflows SET cancelled_at = COALESCE(cancelled_at, @now) WHERE workflow_id = @id",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", workflowId);
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            marked = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return marked == 1 ? ControlCancelResult.Cancelled : ControlCancelResult.NotCancellable;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
        Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockActiveControlAsync(connection, transaction, controlId, cancellationToken).ConfigureAwait(false))
        {
            return ControlCancelResult.ControlEnded;
        }
        var cancelled = await CancelCoreAsync(connection, transaction, jobId, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return cancelled == CancelResult.NotCancellable ? ControlCancelResult.NotCancellable : ControlCancelResult.Cancelled;
    }

    /// <summary>
    /// FOR SHARE conflicts with the lift's UPDATE of lifted_at: a lift that committed first fails the filter
    /// when the row is re-read, and a lift that starts meanwhile waits for this commit.
    /// </summary>
    private async ValueTask<bool> LockActiveControlAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var active = Cmd(
            "SELECT 1 FROM backwave.agent_controls WHERE control_id = @controlId AND lifted_at IS NULL FOR SHARE", connection, transaction);
        active.Parameters.AddWithValue("controlId", controlId);
        return await active.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // One statement, so the epoch and the rows come from one snapshot.
        await using var command = Cmd(
            $"""
            SELECT e.epoch, {ControlColumns}
            FROM backwave.agent_control_epoch e LEFT JOIN backwave.agent_controls c ON c.lifted_at IS NULL
            """,
            connection);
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd("SELECT epoch FROM backwave.agent_control_epoch", connection);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc/>
    public async ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadControlAsync(connection, transaction: null, controlId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Every write of a control row holds the epoch row first, so no apply or lift sees a row this deletes.
        await using (var serialize = Cmd("SELECT epoch FROM backwave.agent_control_epoch FOR NO KEY UPDATE", connection, transaction))
        {
            await serialize.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await using var command = Cmd(
            """
            DELETE FROM backwave.agent_controls c
            WHERE c.scope_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit_holds h WHERE h.hold_id = c.control_id AND h.released_at IS NULL)
              AND CASE c.scope_key
                  WHEN 'run' THEN NOT EXISTS (
                      SELECT 1 FROM backwave.agent_run_attributes a WHERE a.key = @runKey AND a.value = c.scope_value)
                  WHEN 'execution' THEN NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = c.scope_id)
                      AND (c.run_id IS NULL OR NOT EXISTS (
                          SELECT 1 FROM backwave.agent_run_attributes a WHERE a.key = @runKey AND a.value = c.run_id::text))
                  ELSE false
              END
            """,
            connection, transaction);
        command.Parameters.AddWithValue("runKey", RunAttribute.RunKey);
        var deleted = await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    // Runs one control write in the caller's transaction or in one of its own, and enqueues its job only when it
    // wrote. The write moves the epoch before it knows its outcome, so a no-op or a rejected job takes the
    // write back: a rollback of its own transaction, or of a savepoint in the caller's.
    private async ValueTask<T> InControlTransactionAsync<T>(
        DbTransaction? transaction, NewJob? job, DateTimeOffset now, string owner,
        Func<NpgsqlConnection, NpgsqlTransaction, ValueTask<(T Result, bool Wrote)>> write,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        job = job?.WithDistinctParents();
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            await callerTransaction.SaveAsync("control_write", cancellationToken).ConfigureAwait(false);
            var (enlisted, enlistedWrote, enlistedJob, enlistedHint) = await WriteControlAsync(
                callerConnection, callerTransaction, write, job, now, cancellationToken).ConfigureAwait(false);
            if (!enlistedWrote || enlistedJob != EnqueueResult.Ok)
            {
                await callerTransaction.RollbackAsync("control_write", cancellationToken).ConfigureAwait(false);
                if (enlistedJob != EnqueueResult.Ok)
                {
                    throw RejectedJob(job!, owner, enlistedJob);
                }
                return enlisted;
            }
            await callerTransaction.ReleaseAsync("control_write", cancellationToken).ConfigureAwait(false);
            if (enlistedHint is not null)
            {
                await PublishHintAsync(callerConnection, callerTransaction, enlistedHint, cancellationToken).ConfigureAwait(false);
            }
            return enlisted;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (result, wrote, enqueued, hintQueue) = await WriteControlAsync(
            connection, ownTransaction, write, job, now, cancellationToken).ConfigureAwait(false);
        if (!wrote || enqueued != EnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            if (enqueued != EnqueueResult.Ok)
            {
                throw RejectedJob(job!, owner, enqueued);
            }
            return result;
        }
        await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        if (hintQueue is not null)
        {
            _postCommitHints.Request(hintQueue);
        }
        return result;
    }

    private async ValueTask<(T Result, bool Wrote, EnqueueResult Job, string? HintQueue)> WriteControlAsync<T>(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Func<NpgsqlConnection, NpgsqlTransaction, ValueTask<(T Result, bool Wrote)>> write, NewJob? job, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (result, wrote) = await write(connection, transaction).ConfigureAwait(false);
        if (!wrote || job is null)
        {
            return (result, wrote, EnqueueResult.Ok, null);
        }
        var (enqueued, hintQueue) = await EnqueueCoreAsync(connection, transaction, job, now, cancellationToken).ConfigureAwait(false);
        return (result, wrote, enqueued, hintQueue);
    }

    private static InvalidOperationException RejectedJob(NewJob job, string owner, EnqueueResult result)
        => new($"The job {job.JobId} of {owner} cannot be enqueued: {result}.");

    // The UPDATE holds the epoch row to the commit, so every apply and lift takes the next epoch in turn.
    private async ValueTask<long> MoveControlEpochAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "UPDATE backwave.agent_control_epoch SET epoch = epoch + 1 RETURNING epoch", connection, transaction);
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private async ValueTask<ControlRow?> ReadControlAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid controlId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            $"SELECT {ControlColumns} FROM backwave.agent_controls c WHERE c.control_id = @controlId", connection, transaction);
        command.Parameters.AddWithValue("controlId", controlId);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadControl(reader, first: 0) : null;
    }

    private static ControlRow ReadControl(NpgsqlDataReader reader, int first) => new()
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
