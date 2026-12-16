using System.Data;
using System.Data.Common;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

public sealed partial class SqlServerJobStore : IStateBlobStore
{
    /// <inheritdoc/>
    public async ValueTask<StateBlobPutResult> PutStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        StateBlobAddress.Validate(address);
        if (content.Length > options.Bounds.MaxStateBlobBytes)
        {
            throw new StateBlobTooLargeException(workflowId, content.Length, options.Bounds.MaxStateBlobBytes);
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        if (transaction is not null)
        {
            var (callerConnection, callerTransaction) = Enlist(transaction);
            return await PutStateBlobCoreAsync(
                callerConnection, callerTransaction, workflowId, address, content, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await PutStateBlobCoreAsync(connection, ownTransaction, workflowId, address, content, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("state-blob-put", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // A plain insert, with the keys as the arbiters. A concurrent put of the same key waits on the primary key and
    // then fails it. The foreign key check waits for a purge that deleted the workflow row and has not committed,
    // and fails once it has. A refused insert rolls back only itself, so a caller's transaction goes on.
    private async ValueTask<StateBlobPutResult> PutStateBlobCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, ReadOnlyMemory<byte> address,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "INSERT INTO backwave.state_blobs (workflow_id, address, content) VALUES (@workflowId, @address, @content)",
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.Add(Address("address", address));
        command.Parameters.Add("content", SqlDbType.VarBinary, -1).Value = content.ToArray();
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return StateBlobPutResult.Stored;
        }
        catch (SqlException exception) when (IsDuplicate(exception))
        {
            return StateBlobPutResult.AlreadyPresent;
        }
        catch (SqlException exception) when (IsMissingParent(exception))
        {
            return StateBlobPutResult.WorkflowNotFound;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
    {
        StateBlobAddress.Validate(address);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT content FROM backwave.state_blobs WHERE workflow_id = @workflowId AND address = @address",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.Add(Address("address", address));
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is byte[] content
            ? (ReadOnlyMemory<byte>?)content
            : null;
    }

    private static SqlParameter Address(string name, ReadOnlyMemory<byte> address)
        => new(name, SqlDbType.Binary, StateBlobAddress.Length) { Value = address.ToArray() };
}
