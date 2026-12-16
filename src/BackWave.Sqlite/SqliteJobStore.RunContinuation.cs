using System.Data.Common;
using System.Text.Json;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IRunContinuationStore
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
        if (continuation.Output.Length > _options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(continuation.Segment.WorkflowId, continuation.Output.Length, _options.Bounds.MaxStateBlobBytes);
        }
        continuation = continuation with { Segment = continuation.Segment.WithDistinctParents() };
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        if (transaction is not null)
        {
            return await InCallerSavepointAsync(
                transaction,
                async (callerConnection, callerTransaction) =>
                {
                    var (result, _) = await ContinueRunCoreAsync(callerConnection, callerTransaction, continuation, now, cancellationToken).ConfigureAwait(false);
                    return (result, result == WorkflowEnqueueResult.Ok);
                },
                cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var (continued, hintQueues) = await ContinueRunCoreAsync(connection, ownTransaction, continuation, now, cancellationToken).ConfigureAwait(false);
        if (continued != WorkflowEnqueueResult.Ok)
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return continued;
        }
        await FailpointAsync("run-continue", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in hintQueues)
        {
            _hintHub?.Publish(queue);
        }
        return continued;
    }

    private async ValueTask<(WorkflowEnqueueResult Result, List<string> HintQueues)> ContinueRunCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, RunContinuation continuation, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var from = SqliteValueCodec.ToText(continuation.From);
        var states = JsonSerializer.Serialize(continuation.States.Select(s => Convert.ToHexString(s.Span)));
        ContinueFacts? facts = null;
        // SQLite has no unhex before 3.41, so an address set is matched by its hex text among the old segment's blobs.
        await using (var read = Cmd(
            $"""
            SELECT w.cancelled_at IS NOT NULL,
                   EXISTS (SELECT 1 FROM backwave_agent_run_attributes a
                           WHERE a.workflow_id = w.workflow_id AND a.key = '{RunAttribute.RunKey}' AND a.value = $runId),
                   EXISTS (SELECT 1 FROM backwave_agent_run_continuations c WHERE c.workflow_id = w.workflow_id),
                   (SELECT json_group_array(hex(b.address)) FROM backwave_state_blobs b
                    WHERE b.workflow_id = w.workflow_id AND hex(b.address) IN (SELECT value FROM json_each($states)))
            FROM backwave_workflows w
            WHERE w.workflow_id = $from
            """,
            connection, transaction))
        {
            read.Parameters.AddWithValue("$runId", continuation.RunId.ToString("D"));
            read.Parameters.AddWithValue("$from", from);
            read.Parameters.AddWithValue("$states", states);
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                facts = new ContinueFacts(
                    reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2),
                    [.. JsonSerializer.Deserialize<string[]>(reader.GetString(3))!]);
            }
        }
        if (ContinueRefusal(facts, continuation) is { } refused)
        {
            return (refused, []);
        }
        var created = await EnqueueWorkflowCoreAsync(connection, transaction, continuation.Segment, now, cancellationToken)
            .ConfigureAwait(false);
        if (created.Result != WorkflowEnqueueResult.Ok)
        {
            return created;
        }
        if (continuation.States.Select(s => Convert.ToHexString(s.Span)).FirstOrDefault(s => !facts!.HeldStates.Contains(s)) is { } missing)
        {
            throw new ArgumentException($"Segment {continuation.From} holds no state at address {missing}.", nameof(continuation));
        }

        RunAttribute[] rows = [.. continuation.Attributes, new(RunAttribute.RunKey, continuation.RunId.ToString("D"))];
        await using var write = Cmd(
            $"""
            INSERT INTO backwave_state_blobs (workflow_id, address, content)
            SELECT $segment, b.address, b.content FROM backwave_state_blobs b
            WHERE b.workflow_id = $from AND hex(b.address) IN (SELECT value FROM json_each($states))
            ON CONFLICT DO NOTHING;
            INSERT INTO backwave_state_blobs (workflow_id, address, content) VALUES ($segment, $outputAddress, $output)
            ON CONFLICT DO NOTHING;
            INSERT INTO backwave_agent_run_attributes (key, value, workflow_id)
            SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), $segment FROM json_each($rows) WHERE true
            ON CONFLICT DO NOTHING;
            UPDATE backwave_agent_signals SET workflow_id = $segment
            WHERE workflow_id = $from AND consumed_by IS NULL AND {PendingAt("expires_at")};
            UPDATE backwave_agent_budgets SET workflow_id = $segment WHERE workflow_id = $from;
            INSERT INTO backwave_agent_run_continuations (workflow_id, continued_in) VALUES ($from, $segment)
            """,
            connection, transaction);
        write.Parameters.AddWithValue("$from", from);
        write.Parameters.AddWithValue("$segment", SqliteValueCodec.ToText(continuation.Segment.WorkflowId));
        write.Parameters.AddWithValue("$now", SqliteValueCodec.ToTicks(now));
        write.Parameters.AddWithValue("$states", states);
        write.Parameters.AddWithValue("$outputAddress", continuation.OutputAddress.ToArray());
        write.Parameters.AddWithValue("$output", continuation.Output.ToArray());
        write.Parameters.AddWithValue("$rows", JsonSerializer.Serialize(rows.Select(r => new[] { r.Key, r.Value })));
        await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    private static WorkflowEnqueueResult? ContinueRefusal(ContinueFacts? facts, RunContinuation continuation)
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
