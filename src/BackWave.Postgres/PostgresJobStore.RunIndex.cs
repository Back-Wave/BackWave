using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IRunIndexStore
{
    /// <inheritdoc/>
    public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
        WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
        IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(attributes);
        RunAttribute[] rows = [.. attributes];
        if (workflow.IsAppend)
        {
            throw new ArgumentException("A run starts a new workflow, so its definition cannot be an append.", nameof(workflow));
        }
        StateBlobAddress.Validate(stateAddress);
        if (state.Length > _options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(workflow.WorkflowId, state.Length, _options.Bounds.MaxStateBlobBytes);
        }
        if (rows.Any(a => a is null))
        {
            throw new ArgumentException("A run's attributes hold a null.", nameof(attributes));
        }
        if (summary is not null)
        {
            RunSummaryArguments.RequireStartOf(summary, workflow.WorkflowId, _options.Bounds);
        }
        var owned = NewBudget.RunBudgets(workflow.WorkflowId, budgets);
        workflow = workflow.WithDistinctParents();
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var hintQueues = new HashSet<string>(StringComparer.Ordinal);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            // A rejection can come after the first member insert, so a savepoint takes the caller's
            // transaction back to where the start began.
            await callerTransaction.SaveAsync("run_start", cancellationToken).ConfigureAwait(false);
            WorkflowEnqueueResult enlisted;
            try
            {
                enlisted = await StartRunCoreAsync(
                    callerConnection, callerTransaction, workflow, now, stateAddress, state, rows, owned, summary, hintQueues,
                    cancellationToken).ConfigureAwait(false);
            }
            catch when (callerConnection.FullState.HasFlag(ConnectionState.Broken))
            {
                throw;
            }
            catch
            {
                await RollBackIgnoringItsOwnFaultAsync(callerTransaction, "run_start").ConfigureAwait(false);
                throw;
            }
            if (enlisted != WorkflowEnqueueResult.Ok)
            {
                await callerTransaction.RollbackAsync("run_start", cancellationToken).ConfigureAwait(false);
                return enlisted;
            }
            await callerTransaction.ReleaseAsync("run_start", cancellationToken).ConfigureAwait(false);
            foreach (var queue in hintQueues)
            {
                await PublishHintAsync(callerConnection, callerTransaction, queue, cancellationToken).ConfigureAwait(false);
            }
            return enlisted;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await StartRunCoreAsync(
            connection, ownTransaction, workflow, now, stateAddress, state, rows, owned, summary, hintQueues, cancellationToken)
            .ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await FailpointAsync("run-start", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _postCommitHints.Request(queue);
        }
        return result;
    }

    // The caller needs the fault that ended the start, not one from the rollback after it.
    private static async ValueTask RollBackIgnoringItsOwnFaultAsync(NpgsqlTransaction transaction, string savepoint)
    {
        try
        {
            await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async ValueTask<WorkflowEnqueueResult> StartRunCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, WorkflowDefinition workflow, DateTimeOffset now,
        ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state, RunAttribute[] rows, NewBudget[] owned, RunSummaryValues? summary,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var result = await EnqueueWorkflowCoreAsync(connection, transaction, workflow, now, hintQueues, cancellationToken)
            .ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            return result;
        }
        await PutStateBlobCoreAsync(connection, transaction, workflow.WorkflowId, stateAddress, state, cancellationToken)
            .ConfigureAwait(false);
        if (rows.Length > 0)
        {
            await using var index = Cmd(
                """
                INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
                SELECT key, value, @workflowId FROM unnest(@keys::text[], @values::text[]) AS a(key, value)
                ON CONFLICT DO NOTHING
                """,
                connection, transaction);
            index.Parameters.AddWithValue("workflowId", workflow.WorkflowId);
            index.Parameters.AddWithValue("keys", rows.Select(r => r.Key).ToArray());
            index.Parameters.AddWithValue("values", rows.Select(r => r.Value).ToArray());
            await index.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (owned.Length > 0)
        {
            await using var create = Cmd(
                """
                INSERT INTO backwave.agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                SELECT b.key, b.mode, b.unit, b.limit_value, 0, @workflowId
                FROM unnest(@keys::text[], @modes::int[], @units::text[], @limits::bigint[]) AS b(key, mode, unit, limit_value)
                ORDER BY b.key COLLATE "C"
                ON CONFLICT (budget_key) DO UPDATE SET mode = EXCLUDED.mode, limit_value = EXCLUDED.limit_value
                WHERE agent_budgets.workflow_id = EXCLUDED.workflow_id AND agent_budgets.unit = EXCLUDED.unit
                """,
                connection, transaction);
            create.Parameters.AddWithValue("workflowId", workflow.WorkflowId);
            create.Parameters.AddWithValue("keys", owned.Select(b => b.BudgetKey).ToArray());
            create.Parameters.AddWithValue("modes", owned.Select(b => (int)b.Mode).ToArray());
            create.Parameters.AddWithValue("units", owned.Select(b => b.Unit).ToArray());
            create.Parameters.AddWithValue("limits", owned.Select(b => b.Limit).ToArray());
            await create.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (summary is not null)
        {
            await UpsertStartSummaryAsync(connection, transaction, summary, now, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
        string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT workflow_id FROM backwave.agent_run_attributes
            WHERE key = @key AND value = @value AND (@after::uuid IS NULL OR workflow_id > @after::uuid)
            ORDER BY workflow_id
            LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("value", value);
        command.Parameters.AddWithValue("after", (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", Math.Min(limit, _options.Bounds.MaxMonitorPageSize));
        var runs = new List<Guid>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(reader.GetGuid(0));
        }
        return runs;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT key, value FROM backwave.agent_run_attributes WHERE workflow_id = @workflowId", connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        var rows = new List<RunAttribute>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new RunAttribute(reader.GetString(0), reader.GetString(1)));
        }
        // Sorted here, not by the database: an ordinal sort compares UTF-16 code units, which no collation does.
        rows.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey : string.CompareOrdinal(a.Value, b.Value));
        return rows;
    }
}
