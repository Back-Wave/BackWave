using System.Data.Common;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

// A continuation takes the run's inbox row first, as every inbox op does, and then the old segment's workflows row
// FOR UPDATE, as an append does, both to the commit. So a post, a decision, a hold, and a run-scoped budget set of
// the run wait for it or it waits for them, and a cancel mark that commits first refuses it. Then it writes in the
// lock order of the run: the new segment's rows, the signals, the budget rows in ascending key order, and the
// continuation row last.
public sealed partial class OracleJobStore : IRunContinuationStore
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
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            // A refusal or a missing state can come after the segment's first insert, so a savepoint takes the
            // caller's transaction back to where the continuation began.
            callerTransaction.Save("run_continue");
            WorkflowEnqueueResult enlisted;
            try
            {
                enlisted = await ContinueRunCoreAsync(callerConnection, callerTransaction, continuation, now, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                callerTransaction.Rollback("run_continue");
                throw;
            }
            if (enlisted != WorkflowEnqueueResult.Ok)
            {
                callerTransaction.Rollback("run_continue");
            }
            return enlisted;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await ContinueRunCoreAsync(connection, ownTransaction, continuation, now, cancellationToken).ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await FailpointAsync("run-continue", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // The new segment is written through the Core create. The pending signals, unconsumed and not expired, and the
    // run-scoped budget rows move to it; the other signals, the holds, and the reservations stay with the old segment.
    private async ValueTask<WorkflowEnqueueResult> ContinueRunCoreAsync(
        OracleConnection connection, OracleTransaction transaction, RunContinuation continuation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (from, segment) = (continuation.From, continuation.Segment.WorkflowId);
        await TakeInboxAsync(connection, transaction, ":runId", Raw("runId", continuation.RunId), cancellationToken).ConfigureAwait(false);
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

        foreach (var slice in states.Chunk(MaxInListIds))
        {
            await using var copy = Cmd(
                $"""
                INSERT INTO backwave.state_blobs (workflow_id, address, content)
                SELECT :segment, b.address, b.content FROM backwave.state_blobs b
                WHERE b.workflow_id = :fromId AND b.address IN ({ParameterList("s", slice.Length)})
                """,
                connection, transaction);
            copy.Parameters.Add(Raw("segment", segment));
            copy.Parameters.Add(Raw("fromId", from));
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
        await using (var read = Cmd("SELECT budget_key FROM backwave.agent_budgets WHERE workflow_id = :fromId", connection, transaction))
        {
            read.Parameters.Add(Raw("fromId", from));
            await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                budgets.Add(reader.GetString(0));
            }
        }
        budgets.Sort(StringComparer.Ordinal);
        await using var move = Cmd(
            $"""
            BEGIN
                UPDATE backwave.agent_signals SET workflow_id = :segment
                WHERE workflow_id = :fromId AND consumed_by IS NULL AND {PendingAt("expires_at")};
                {(budgets.Count == 0 ? "" : LockBudgetRows + "UPDATE backwave.agent_budgets SET workflow_id = :segment WHERE workflow_id = :fromId;")}
                INSERT INTO backwave.agent_run_continuations (workflow_id, continued_in) VALUES (:fromId, :segment);
            END;
            """,
            connection, transaction);
        move.Parameters.Add(Raw("segment", segment));
        move.Parameters.Add(Raw("fromId", from));
        move.Parameters.Add(Long("now", now.UtcTicks));
        if (budgets.Count > 0)
        {
            AddBudgetKeys(move, budgets);
        }
        await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    // Whether the old segment has the $run row with the run id, and whether it continued before.
    private async ValueTask<(bool OfRun, bool Continued)> ReadContinueFactsAsync(
        OracleConnection connection, OracleTransaction transaction, RunContinuation continuation, CancellationToken cancellationToken)
    {
        await using var read = Cmd(
            $"""
            SELECT (SELECT COUNT(*) FROM backwave.agent_run_attributes a
                    WHERE a.workflow_id = :fromId AND a.key = '{RunAttribute.RunKey}' AND a.value = :run),
                   (SELECT COUNT(*) FROM backwave.agent_run_continuations c WHERE c.workflow_id = :fromId)
            FROM dual
            """,
            connection, transaction);
        read.Parameters.Add(Raw("fromId", continuation.From));
        read.Parameters.Add(Str("run", continuation.RunId.ToString("D")));
        await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0) > 0, reader.GetInt32(1) > 0);
    }

    // The addresses of `states` that the old segment holds, as hex.
    private async ValueTask<HashSet<string>> HeldStatesAsync(
        OracleConnection connection, OracleTransaction transaction, Guid from, byte[][] states, CancellationToken cancellationToken)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in states.Chunk(MaxInListIds))
        {
            await using var read = Cmd(
                $"SELECT address FROM backwave.state_blobs WHERE workflow_id = :fromId AND address IN ({ParameterList("s", slice.Length)})",
                connection, transaction);
            read.Parameters.Add(Raw("fromId", from));
            AddAddresses(read, slice);
            await using var reader = (OracleDataReader)await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                held.Add(Convert.ToHexString((byte[])reader.GetValue(0)));
            }
        }
        return held;
    }

    private static void AddAddresses(OracleCommand command, byte[][] addresses)
    {
        for (var i = 0; i < addresses.Length; i++)
        {
            command.Parameters.Add(Address($"s{i}", addresses[i]));
        }
    }
}
