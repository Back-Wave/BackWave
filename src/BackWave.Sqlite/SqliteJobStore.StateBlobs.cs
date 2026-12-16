using System.Data.Common;
using BackWave.Sqlite.Internal;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite;

public sealed partial class SqliteJobStore : IStateBlobStore
{
    /// <inheritdoc/>
    public async ValueTask<StateBlobPutResult> PutStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        StateBlobAddress.Validate(address);
        if (content.Length > _options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(workflowId, content.Length, _options.Bounds.MaxStateBlobBytes);
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        if (transaction is not null)
        {
            return await InCallerSavepointAsync(
                transaction,
                async (callerConnection, callerTransaction) => (await PutStateBlobCoreAsync(
                    callerConnection, callerTransaction, workflowId, address, content, cancellationToken).ConfigureAwait(false), true),
                cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = connection.BeginWriteCancellable(cancellationToken);
        var result = await PutStateBlobCoreAsync(connection, ownTransaction, workflowId, address, content, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("state-blob-put", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // The insert reads the workflow row in the same write, so a workflow that is gone stores nothing, and the
    // insert never depends on a foreign-key check the caller's connection may not run.
    private async ValueTask<StateBlobPutResult> PutStateBlobCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid workflowId, ReadOnlyMemory<byte> address,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            INSERT INTO backwave_state_blobs (workflow_id, address, content)
            SELECT workflow_id, $address, $content FROM backwave_workflows WHERE workflow_id = $workflowId
            ON CONFLICT (workflow_id, address) DO NOTHING;
            SELECT EXISTS (SELECT 1 FROM backwave_workflows WHERE workflow_id = $workflowId), changes()
            """,
            connection, transaction);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        command.Parameters.AddWithValue("$address", address.ToArray());
        command.Parameters.AddWithValue("$content", content.ToArray());
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1)) switch
        {
            (0, _) => StateBlobPutResult.WorkflowNotFound,
            (_, 1) => StateBlobPutResult.Stored,
            _ => StateBlobPutResult.AlreadyPresent,
        };
    }

    /// <inheritdoc/>
    public async ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
    {
        StateBlobAddress.Validate(address);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT content FROM backwave_state_blobs WHERE workflow_id = $workflowId AND address = $address",
            connection);
        command.Parameters.AddWithValue("$workflowId", SqliteValueCodec.ToText(workflowId));
        command.Parameters.AddWithValue("$address", address.ToArray());
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is byte[] content
            ? (ReadOnlyMemory<byte>?)content
            : null;
    }
}
