using System.Data.Common;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

// A continuation takes the run's inbox row first, as every inbox op does, and then reads the old segment's cancel
// mark under the share lock of an append, held to the commit. So a post, a decision, a hold, and a run-scoped
// budget set of the run wait for it or it waits for them, and a cancel mark that commits first refuses it.
public sealed partial class PostgresJobStore : IRunContinuationStore
{
    // The run's current segment from @workflowId on: the end of its chain of continuations.
    private const string CurrentSegment =
        """
        (WITH RECURSIVE chain (workflow_id, depth) AS (
            SELECT @workflowId::uuid, 0
            UNION ALL
            SELECT c.continued_in, chain.depth + 1
            FROM backwave.agent_run_continuations c
            JOIN chain ON c.workflow_id = chain.workflow_id
        )
        SELECT workflow_id FROM chain ORDER BY depth DESC LIMIT 1)
        """;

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
        if (continuation.Output.Length > _options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(continuation.Segment.WorkflowId, continuation.Output.Length, _options.Bounds.MaxStateBlobBytes);
        }
        continuation = continuation with { Segment = continuation.Segment.WithDistinctParents() };
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var hintQueues = new HashSet<string>(StringComparer.Ordinal);
        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            // A refusal or a missing state can come after the segment's first insert, so a savepoint takes the
            // caller's transaction back to where the continuation began.
            await callerTransaction.SaveAsync("run_continue", cancellationToken).ConfigureAwait(false);
            WorkflowEnqueueResult enlisted;
            try
            {
                enlisted = await ContinueRunCoreAsync(callerConnection, callerTransaction, continuation, now, hintQueues, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                await callerTransaction.RollbackAsync("run_continue", cancellationToken).ConfigureAwait(false);
                throw;
            }
            if (enlisted != WorkflowEnqueueResult.Ok)
            {
                await callerTransaction.RollbackAsync("run_continue", cancellationToken).ConfigureAwait(false);
                return enlisted;
            }
            await callerTransaction.ReleaseAsync("run_continue", cancellationToken).ConfigureAwait(false);
            foreach (var queue in hintQueues)
            {
                await PublishHintAsync(callerConnection, callerTransaction, queue, cancellationToken).ConfigureAwait(false);
            }
            return enlisted;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await ContinueRunCoreAsync(connection, ownTransaction, continuation, now, hintQueues, cancellationToken)
            .ConfigureAwait(false);
        if (result != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        await FailpointAsync("run-continue", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _postCommitHints.Request(queue);
        }
        return result;
    }

    // The new segment is written through the Core create. The pending signals, unconsumed and not expired, and the
    // run-scoped budget rows move to it; the other signals, the holds, and the reservations stay with the old segment.
    private async ValueTask<WorkflowEnqueueResult> ContinueRunCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RunContinuation continuation, DateTimeOffset now,
        HashSet<string> hintQueues, CancellationToken cancellationToken)
    {
        var (from, segment) = (continuation.From, continuation.Segment.WorkflowId);
        var states = continuation.States.Select(s => s.ToArray()).ToArray();
        ContinueFacts? facts = null;
        await using (var read = Cmd(
            TakeInbox("@runId") +
            $"""
            SELECT w.cancelled_at IS NOT NULL,
                   EXISTS (SELECT 1 FROM backwave.agent_run_attributes a
                           WHERE a.workflow_id = w.workflow_id AND a.key = '{RunAttribute.RunKey}' AND a.value = @run),
                   EXISTS (SELECT 1 FROM backwave.agent_run_continuations c WHERE c.workflow_id = w.workflow_id),
                   ARRAY(SELECT b.address FROM backwave.state_blobs b WHERE b.workflow_id = w.workflow_id AND b.address = ANY(@states))
            FROM backwave.workflows w
            WHERE w.workflow_id = @from
            FOR SHARE OF w
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("runId", continuation.RunId);
            read.Parameters.AddWithValue("run", continuation.RunId.ToString("D"));
            read.Parameters.AddWithValue("from", from);
            read.Parameters.AddWithValue("states", states);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                facts = new ContinueFacts(
                    reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2),
                    [.. reader.GetFieldValue<byte[][]>(3).Select(Convert.ToHexString)]);
            }
        }
        if (Refusal(facts, continuation) is { } refused)
        {
            return refused;
        }
        var created = await EnqueueWorkflowCoreAsync(connection, transaction, continuation.Segment, now, hintQueues, cancellationToken)
            .ConfigureAwait(false);
        if (created != WorkflowEnqueueResult.Ok)
        {
            return created;
        }
        if (continuation.States.Select(s => Convert.ToHexString(s.Span)).FirstOrDefault(s => !facts!.HeldStates.Contains(s)) is { } missing)
        {
            throw new ArgumentException($"Segment {from} holds no state at address {missing}.", nameof(continuation));
        }

        RunAttribute[] rows = [.. continuation.Attributes, new(RunAttribute.RunKey, continuation.RunId.ToString("D"))];
        await using var write = Cmd(
            $"""
            INSERT INTO backwave.state_blobs (workflow_id, address, content)
            SELECT @segment, b.address, b.content FROM backwave.state_blobs b
            WHERE b.workflow_id = @from AND b.address = ANY(@states)
            ON CONFLICT DO NOTHING;
            INSERT INTO backwave.state_blobs (workflow_id, address, content) VALUES (@segment, @outputAddress, @output)
            ON CONFLICT DO NOTHING;
            INSERT INTO backwave.agent_run_attributes (key, value, workflow_id)
            SELECT key, value, @segment FROM unnest(@keys::text[], @values::text[]) AS a(key, value)
            ON CONFLICT DO NOTHING;
            UPDATE backwave.agent_signals SET workflow_id = @segment
            WHERE workflow_id = @from AND consumed_by IS NULL AND {PendingAt("expires_at")};
            SELECT 1 FROM backwave.agent_budgets WHERE workflow_id = @from ORDER BY budget_key FOR UPDATE;
            UPDATE backwave.agent_budgets SET workflow_id = @segment WHERE workflow_id = @from;
            INSERT INTO backwave.agent_run_continuations (workflow_id, continued_in) VALUES (@from, @segment)
            """,
            connection, transaction);
        write.Parameters.AddWithValue("from", from);
        write.Parameters.AddWithValue("segment", segment);
                write.Parameters.AddWithValue("now", now.UtcTicks);
        write.Parameters.AddWithValue("states", states);
        write.Parameters.AddWithValue("outputAddress", continuation.OutputAddress.ToArray());
        write.Parameters.AddWithValue("output", continuation.Output.ToArray());
        write.Parameters.AddWithValue("keys", rows.Select(r => r.Key).ToArray());
        write.Parameters.AddWithValue("values", rows.Select(r => r.Value).ToArray());
        await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    // What a continuation returns before it writes, in the order the contract checks: the old segment is gone, is
    // not a segment of the run, continued before, or was cancelled. Null when it goes on to create the segment.
    private static WorkflowEnqueueResult? Refusal(ContinueFacts? facts, RunContinuation continuation)
    {
        if (facts is null)
        {
            return WorkflowEnqueueResult.WorkflowNotFound;
        }
        if (!facts.OfRun)
        {
            throw new ArgumentException(
                $"Workflow {continuation.From} is not a segment of run {continuation.RunId}: it has no $run row with the run id.", nameof(continuation));
        }
        if (facts.Continued)
        {
            return WorkflowEnqueueResult.DuplicateWorkflow;
        }
        return facts.Cancelled ? WorkflowEnqueueResult.WorkflowCancelled : null;
    }

    private sealed record ContinueFacts(bool Cancelled, bool OfRun, bool Continued, HashSet<string> HeldStates);
}
