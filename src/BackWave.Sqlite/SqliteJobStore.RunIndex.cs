using System.Data.Common;
using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IRunIndexStore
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

        if (transaction is not null)
        {
            return await InCallerSavepointAsync(
                transaction,
                async (callerConnection, callerTransaction) =>
                {
                    var (enlisted, _) = await StartRunCoreAsync(
                        callerConnection, callerTransaction, workflow, now, stateAddress, state, rows, owned, summary, cancellationToken)
                        .ConfigureAwait(false);
                    return (enlisted, enlisted == WorkflowEnqueueResult.Ok);
                },
                cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var (result, hintQueues) = await StartRunCoreAsync(
            connection, ownTransaction, workflow, now, stateAddress, state, rows, owned, summary, cancellationToken).ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await FailpointAsync("run-start", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _hintHub?.Publish(queue);
        }
        return result;
    }

    private async ValueTask<(WorkflowEnqueueResult Result, List<string> HintQueues)> StartRunCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, WorkflowDefinition workflow, DateTimeOffset now,
        ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state, RunAttribute[] rows, NewBudget[] owned, RunSummaryValues? summary,
        CancellationToken cancellationToken)
    {
        var enqueued = await EnqueueWorkflowCoreAsync(connection, transaction, workflow, now, cancellationToken)
            .ConfigureAwait(false);
        if (enqueued.Result != WorkflowEnqueueResult.Ok)
        {
            return enqueued;
        }
        await PutStateBlobCoreAsync(connection, transaction, workflow.WorkflowId, stateAddress, state, cancellationToken)
            .ConfigureAwait(false);
        if (rows.Length > 0)
        {
            await using var index = Cmd(
                """
                INSERT INTO backwave_agent_run_attributes (key, value, workflow_id)
                SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), $workflowId FROM json_each($rows) WHERE true
                ON CONFLICT DO NOTHING
                """,
                connection, transaction);
            index.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflow.WorkflowId));
            index.Parameters.AddWithValue("$rows", JsonSerializer.Serialize(rows.Select(r => new[] { r.Key, r.Value })));
            await index.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (owned.Length > 0)
        {
            await using var create = Cmd(
                """
                INSERT INTO backwave_agent_budgets (budget_key, mode, unit, limit_value, consumed, workflow_id)
                SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]'),
                       json_extract(value, '$[3]'), 0, $workflowId
                FROM json_each($budgets) WHERE true
                ON CONFLICT (budget_key) DO UPDATE SET mode = excluded.mode, limit_value = excluded.limit_value
                WHERE backwave_agent_budgets.workflow_id = excluded.workflow_id AND backwave_agent_budgets.unit = excluded.unit
                """,
                connection, transaction);
            create.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflow.WorkflowId));
            create.Parameters.AddWithValue(
                "$budgets", JsonSerializer.Serialize(owned.Select(b => new object?[] { b.BudgetKey, (int)b.Mode, b.Unit, b.Limit })));
            await create.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (summary is not null)
        {
            await UpsertStartSummaryAsync(connection, transaction, summary, now, cancellationToken).ConfigureAwait(false);
        }
        return enqueued;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
        string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var page = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT workflow_id FROM backwave_agent_run_attributes
            WHERE key = $key AND value = $value AND workflow_id > $after
            ORDER BY workflow_id
            LIMIT $limit
            """,
            connection);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$after", PageCursor(after));
        command.Parameters.AddWithValue("$limit", page);
        var runs = new List<Guid>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(SqliteValueCodec.ToGuid(reader.GetString(0)));
        }
        return runs;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT key, value FROM backwave_agent_run_attributes WHERE workflow_id = $workflowId", connection);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        var rows = new List<RunAttribute>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new RunAttribute(reader.GetString(0), reader.GetString(1)));
        }
        // Sorted here, not by the database: an ordinal sort compares UTF-16 code units, and SQLite's BINARY
        // collation compares UTF-8 bytes, which put a character above U+FFFF after U+E000 to U+FFFF, not before.
        rows.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey : string.CompareOrdinal(a.Value, b.Value));
        return rows;
    }
}
