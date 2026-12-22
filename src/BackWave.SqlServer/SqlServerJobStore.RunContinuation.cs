using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// A continuation takes the run's inbox row first, as every inbox op does, so a post, a decision, a hold, and a
// run-scoped budget set of the run wait for it or it waits for them. Then it reads the old segment's workflows row
// in a shared lock to the commit, as an append does, so a cancel mark that commits first refuses it and a cancel mark
// that comes later waits for its commit. Then it writes in the lock order of the run: the new segment's rows, the
// signals, the budget rows one key per statement in ascending key order, and the continuation row last.
public sealed partial class SqlServerJobStore : IRunContinuationStore
{
    /// <inheritdoc/>
    public async ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
        RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        ArgumentNullException.ThrowIfNull(continuation.Segment);
        ArgumentNullException.ThrowIfNull(continuation.Attributes);
        ArgumentNullException.ThrowIfNull(continuation.States);
        if (continuation.Segment.IsAppend)
        {
            throw new ArgumentException("A run continues in a new workflow, so its segment cannot be an append.", nameof(continuation));
        }
        if (continuation.Attributes.Any(a => a is null))
        {
            throw new ArgumentException("A continuation's attributes hold a null.", nameof(continuation));
        }
        StateBlobAddress.Validate(continuation.OutputAddress);
        foreach (var address in continuation.States)
        {
            StateBlobAddress.Validate(address);
        }
        if (continuation.Output.Length > options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(continuation.Segment.WorkflowId, continuation.Output.Length, options.Bounds.MaxStateBlobBytes);
        }
        continuation = continuation with { Segment = continuation.Segment.WithDistinctParents() };
        return await InWriteTransactionAsync(
            transaction, "run_continue",
            async (connection, writing) =>
            {
                var result = await ContinueRunCoreAsync(connection, writing, continuation, now, cancellationToken).ConfigureAwait(false);
                return (result, result == WorkflowEnqueueResult.Ok);
            },
            cancellationToken, InboxTake("@runId", "runId", continuation.RunId, cancellationToken)).ConfigureAwait(false);
    }

    // The new segment is written through the Core create. The pending signals, unconsumed and not expired, and the
    // run-scoped budget rows move to it; the other signals, the holds, and the reservations stay with the old segment.
    // The move of the budget rows seeks them in the workflow index: a scan would ask for an update lock on every
    // budget row and wait for a reserve on any other budget.
    private async ValueTask<WorkflowEnqueueResult> ContinueRunCoreAsync(
        SqlConnection connection, SqlTransaction transaction, RunContinuation continuation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (from, segment) = (continuation.From, continuation.Segment.WorkflowId);
        var target = await LockAppendTargetAsync(connection, transaction, from, cancellationToken).ConfigureAwait(false);
        if (target == WorkflowEnqueueResult.WorkflowNotFound)
        {
            return target;
        }
        var (ofRun, continued) = await ReadContinueFactsAsync(connection, transaction, continuation, cancellationToken).ConfigureAwait(false);
        if (!ofRun)
        {
            throw new ArgumentException(
                $"Workflow {from} is not a segment of run {continuation.RunId}: it has no $run row with the run id.", nameof(continuation));
        }
        if (continued)
        {
            return WorkflowEnqueueResult.DuplicateWorkflow;
        }
        if (target != WorkflowEnqueueResult.Ok)
        {
            return target;
        }
        byte[][] states = [.. continuation.States.Select(s => s.ToArray()).DistinctBy(Convert.ToHexString)];
        var held = await HeldStatesAsync(connection, transaction, from, states, cancellationToken).ConfigureAwait(false);
        var created = await EnqueueWorkflowCoreAsync(connection, transaction, continuation.Segment, now, cancellationToken)
            .ConfigureAwait(false);
        if (created != WorkflowEnqueueResult.Ok)
        {
            return created;
        }
        if (states.Select(Convert.ToHexString).FirstOrDefault(s => !held.Contains(s)) is { } missing)
        {
            throw new ArgumentException($"Segment {from} holds no state at address {missing}.", nameof(continuation));
        }

        foreach (var slice in states.Chunk(MaxIdsPerCommand))
        {
            await using var copy = Cmd(
                $"""
                INSERT INTO backwave.state_blobs (workflow_id, address, content)
                SELECT @segment, b.address, b.content FROM backwave.state_blobs b
                WHERE b.workflow_id = @fromId AND b.address IN ({ParameterList("s", slice.Length)})
                """,
                connection, transaction);
            copy.Parameters.AddWithValue("segment", segment);
            copy.Parameters.AddWithValue("fromId", from);
            AddAddresses(copy, slice);
            await copy.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        // The output at the address of a copied state keeps the copy.
        await PutStateBlobCoreAsync(connection, transaction, segment, continuation.OutputAddress, continuation.Output, cancellationToken)
            .ConfigureAwait(false);
        await IndexRunAsync(
            connection, transaction, segment,
            [.. continuation.Attributes, new RunAttribute(RunAttribute.RunKey, continuation.RunId.ToString("D"))],
            cancellationToken).ConfigureAwait(false);

        var budgets = new List<string>();
        await using (var read = Cmd("SELECT budget_key FROM backwave.agent_budgets WHERE workflow_id = @fromId", connection, transaction))
        {
            read.Parameters.AddWithValue("fromId", from);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                budgets.Add(reader.GetString(0));
            }
        }
        budgets.Sort(StringComparer.Ordinal);
        await using var move = Cmd(
            $"""
            UPDATE backwave.agent_signals SET workflow_id = @segment
            WHERE workflow_id = @fromId AND consumed_by IS NULL AND live_until > @now;
            {(budgets.Count == 0 ? "" : LockBudgetRows + "UPDATE b SET workflow_id = @segment FROM backwave.agent_budgets b WITH (FORCESEEK) WHERE b.workflow_id = @fromId;")}
            INSERT INTO backwave.agent_run_continuations (workflow_id, continued_in) VALUES (@fromId, @segment);
            """,
            connection, transaction);
        move.Parameters.AddWithValue("segment", segment);
        move.Parameters.AddWithValue("fromId", from);
        move.Parameters.AddWithValue("now", now.UtcTicks);
        if (budgets.Count > 0)
        {
            move.Parameters.Add(BudgetKeys(budgets));
        }
        await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await FailpointAsync("run-continue", cancellationToken).ConfigureAwait(false);
        return created;
    }

    // Whether the old segment has the $run row with the run id, and whether it continued before.
    private async ValueTask<(bool OfRun, bool Continued)> ReadContinueFactsAsync(
        SqlConnection connection, SqlTransaction transaction, RunContinuation continuation, CancellationToken cancellationToken)
    {
        await using var read = Cmd(
            $"""
            SELECT (SELECT COUNT(*) FROM backwave.agent_run_attributes a
                    WHERE a.workflow_id = @fromId AND {SameText("a.[key]", $"N'{RunAttribute.RunKey}'")} AND {SameText("a.[value]", "@run")}),
                   (SELECT COUNT(*) FROM backwave.agent_run_continuations c WHERE c.workflow_id = @fromId)
            """,
            connection, transaction);
        read.Parameters.AddWithValue("fromId", continuation.From);
        read.Parameters.Add("run", SqlDbType.NVarChar, RunAttribute.MaxValueLength).Value = continuation.RunId.ToString("D");
        await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0) > 0, reader.GetInt32(1) > 0);
    }

    // The addresses of `states` that the old segment holds, as hex.
    private async ValueTask<HashSet<string>> HeldStatesAsync(
        SqlConnection connection, SqlTransaction transaction, Guid from, byte[][] states, CancellationToken cancellationToken)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in states.Chunk(MaxIdsPerCommand))
        {
            await using var read = Cmd(
                $"SELECT address FROM backwave.state_blobs WHERE workflow_id = @fromId AND address IN ({ParameterList("s", slice.Length)})",
                connection, transaction);
            read.Parameters.AddWithValue("fromId", from);
            AddAddresses(read, slice);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                held.Add(Convert.ToHexString(reader.GetFieldValue<byte[]>(0)));
            }
        }
        return held;
    }

    private static void AddAddresses(SqlCommand command, byte[][] addresses)
    {
        for (var i = 0; i < addresses.Length; i++)
        {
            command.Parameters.Add(Address($"s{i}", addresses[i]));
        }
    }
}
