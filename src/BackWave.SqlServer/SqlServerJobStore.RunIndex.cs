using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IRunIndexStore
{
    // A row constructor list holds at most 1000 rows, and two parameters a row keep a statement under the limit of
    // 2100 parameters.
    private const int IndexRowsPerStatement = 1000;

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
        if (state.Length > options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(workflow.WorkflowId, state.Length, options.Bounds.MaxStateBlobBytes);
        }
        if (rows.Any(a => a is null))
        {
            throw new ArgumentException("A run's attributes hold a null.", nameof(attributes));
        }
        if (summary is not null)
        {
            RunSummaryArguments.RequireStartOf(summary, workflow.WorkflowId, options.Bounds);
        }
        var owned = NewBudget.RunBudgets(workflow.WorkflowId, budgets);
        workflow = workflow.WithDistinctParents();
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        if (transaction is not null)
        {
            return await InSavepointAsync(
                transaction, "run_start",
                async (connection, callerTransaction) =>
                {
                    var enlisted = await StartRunCoreAsync(
                        connection, callerTransaction, workflow, now, stateAddress, state, rows, owned, summary, cancellationToken)
                        .ConfigureAwait(false);
                    return (enlisted, enlisted == WorkflowEnqueueResult.Ok);
                }).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await StartRunCoreAsync(
            connection, ownTransaction, workflow, now, stateAddress, state, rows, owned, summary, cancellationToken).ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await FailpointAsync("run-start", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<WorkflowEnqueueResult> StartRunCoreAsync(
        SqlConnection connection, SqlTransaction transaction, WorkflowDefinition workflow, DateTimeOffset now,
        ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state, RunAttribute[] rows, NewBudget[] owned, RunSummaryValues? summary,
        CancellationToken cancellationToken)
    {
        var result = await EnqueueWorkflowCoreAsync(connection, transaction, workflow, now, cancellationToken).ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            return result;
        }
        await PutStateBlobCoreAsync(connection, transaction, workflow.WorkflowId, stateAddress, state, cancellationToken)
            .ConfigureAwait(false);
        await IndexRunAsync(connection, transaction, workflow.WorkflowId, rows, cancellationToken).ConfigureAwait(false);
        if (owned.Length > 0)
        {
            await CreateRunBudgetsAsync(connection, transaction, workflow.WorkflowId, owned, cancellationToken).ConfigureAwait(false);
        }
        if (summary is not null)
        {
            await ReplaceRunSummaryAsync(connection, transaction, summary, now, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private async Task IndexRunAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, RunAttribute[] rows, CancellationToken cancellationToken)
    {
        foreach (var chunk in rows.DistinctBy(row => (row.Key, row.Value)).Chunk(IndexRowsPerStatement))
        {
            await using var index = Cmd(
                "INSERT INTO backwave.agent_run_attributes ([key], [value], workflow_id) VALUES " +
                string.Join(", ", chunk.Select((_, i) => $"(@k{i}, @v{i}, @workflowId)")),
                connection, transaction);
            index.Parameters.AddWithValue("workflowId", workflowId);
            for (var i = 0; i < chunk.Length; i++)
            {
                index.Parameters.Add($"k{i}", SqlDbType.NVarChar, RunAttribute.MaxKeyLength).Value = chunk[i].Key;
                index.Parameters.Add($"v{i}", SqlDbType.NVarChar, RunAttribute.MaxValueLength).Value = chunk[i].Value;
            }
            await index.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
        string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var take = ClampPage(limit, nameof(limit));
        // No row holds a longer key or value, and the sized parameters below would cut one down to a row's.
        if (key.Length > RunAttribute.MaxKeyLength || value.Length > RunAttribute.MaxValueLength)
        {
            return [];
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The page is in SQL Server's uniqueidentifier order, a range of the primary key
        // ([key], key_bytes, [value], value_bytes, workflow_id).
        await using var command = Cmd(
            $"""
             SELECT TOP (@take) workflow_id FROM backwave.agent_run_attributes
             WHERE {SameText("[key]", "@key")} AND {SameText("[value]", "@value")}{(after is null ? "" : " AND workflow_id > @after")}
             ORDER BY workflow_id
             """,
            connection);
        command.Parameters.Add("key", SqlDbType.NVarChar, RunAttribute.MaxKeyLength).Value = key;
        command.Parameters.Add("value", SqlDbType.NVarChar, RunAttribute.MaxValueLength).Value = value;
        if (after is { } afterId)
        {
            command.Parameters.AddWithValue("after", afterId);
        }
        command.Parameters.AddWithValue("take", take);
        var runs = new List<Guid>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(reader.GetGuid(0));
        }
        return runs;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT [key], [value] FROM backwave.agent_run_attributes WHERE workflow_id = @workflowId", connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        var rows = new List<RunAttribute>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new RunAttribute(reader.GetString(0), reader.GetString(1)));
        }
        // Sorted here, not by the database, so the order is the ordinal one whatever the collation does.
        rows.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey : string.CompareOrdinal(a.Value, b.Value));
        return rows;
    }
}
