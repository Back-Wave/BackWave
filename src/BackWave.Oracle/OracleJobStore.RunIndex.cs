using System.Data.Common;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IRunIndexStore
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
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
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
        OracleConnection connection, OracleTransaction transaction, WorkflowDefinition workflow, DateTimeOffset now,
        ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state, RunAttribute[] rows, NewBudget[] owned, RunSummaryValues? summary,
        CancellationToken cancellationToken)
    {
        var result = await EnqueueWorkflowCoreAsync(connection, transaction, workflow, now, cancellationToken)
            .ConfigureAwait(false);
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

    // The index rows of a new workflow, each distinct row once.
    private async Task IndexRunAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, RunAttribute[] rows, CancellationToken cancellationToken)
    {
        var distinct = rows.DistinctBy(row => (row.Key, row.Value)).ToArray();
        if (distinct.Length == 0)
        {
            return;
        }
        await using var index = Cmd(
            """
            INSERT INTO backwave.agent_run_attributes (key, value, workflow_id, run_id)
            VALUES (:key, :value, :workflowId, :runId)
            """,
            connection, transaction);
        index.ArrayBindCount = distinct.Length;
        index.Parameters.Add(new OracleParameter("key", OracleDbType.Varchar2) { Value = distinct.Select(r => r.Key).ToArray() });
        index.Parameters.Add(new OracleParameter("value", OracleDbType.Varchar2) { Value = distinct.Select(r => r.Value).ToArray() });
        index.Parameters.Add(RawArray("workflowId", [.. distinct.Select(_ => workflowId)]));
        index.Parameters.Add(new OracleParameter("runId", OracleDbType.Raw)
        {
            Size = 16,
            Value = distinct.Select(r => RunIdOf(r)?.ToByteArray()).ToArray(),
        });
        await index.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The run id a $run row names, so a query finds a workflow's run without converting text to RAW. Only the
    // "D" text of a Guid counts, which is the text every writer of the row uses.
    private static Guid? RunIdOf(RunAttribute row)
        => row.Key == RunAttribute.RunKey && Guid.TryParseExact(row.Value, "D", out var runId) && row.Value == runId.ToString("D")
            ? runId
            : null;

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
        string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var take = ClampPage(limit, nameof(limit));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The page is in the byte order of the RAW id, a range of the primary key (key, value, workflow_id).
        await using var command = Cmd(
            $"""
             SELECT workflow_id FROM backwave.agent_run_attributes
             WHERE NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:key, 'NLS_SORT=BINARY') AND NLSSORT(value, 'NLS_SORT=BINARY') = NLSSORT(:value, 'NLS_SORT=BINARY'){(after is null ? "" : " AND workflow_id > :after")}
             ORDER BY workflow_id
             FETCH FIRST :take ROWS ONLY
             """,
            connection);
        command.Parameters.Add(Str("key", key));
        command.Parameters.Add(Str("value", value));
        if (after is { } afterId)
        {
            command.Parameters.Add(Raw("after", afterId));
        }
        command.Parameters.Add(Int("take", take));
        var runs = new List<Guid>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(ReadGuid(reader, 0));
        }
        return runs;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT key, value FROM backwave.agent_run_attributes WHERE workflow_id = :workflowId", connection);
        command.Parameters.Add(Raw("workflowId", workflowId));
        var rows = new List<RunAttribute>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new RunAttribute(reader.GetString(0), reader.GetString(1)));
        }
        // Sorted here, not by the database: an ordinal sort compares UTF-16 code units, which no collation does.
        rows.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key) is var byKey and not 0 ? byKey : string.CompareOrdinal(a.Value, b.Value));
        return rows;
    }
}
