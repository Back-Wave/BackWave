using System.Data.Common;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres;

public sealed partial class PostgresJobStore : IStateBlobStore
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
            var (callerConnection, callerTransaction) = Enlist(transaction);
            return await PutStateBlobCoreAsync(
                callerConnection, callerTransaction, workflowId, address, content, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await PutStateBlobCoreAsync(connection, ownTransaction, workflowId, address, content, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("state-blob-put", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitCountedAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // The key share lock keeps the workflow row from a concurrent purge until the put commits, so the insert
    // never meets a foreign-key error, and a workflow deleted first reads as no row. An append's share lock
    // does not conflict with it.
    private async ValueTask<StateBlobPutResult> PutStateBlobCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid workflowId, ReadOnlyMemory<byte> address,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            """
            WITH target AS (
                SELECT workflow_id FROM backwave.workflows WHERE workflow_id = @workflowId FOR KEY SHARE
            ),
            stored AS (
                INSERT INTO backwave.state_blobs (workflow_id, address, content)
                SELECT workflow_id, @address, @content FROM target
                ON CONFLICT (workflow_id, address) DO NOTHING
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM target), (SELECT count(*) FROM stored)
            """,
            connection, transaction);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.AddWithValue("address", address.ToArray());
        command.Parameters.AddWithValue("content", content.ToArray());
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT content FROM backwave.state_blobs WHERE workflow_id = @workflowId AND address = @address",
            connection);
        command.Parameters.AddWithValue("workflowId", workflowId);
        command.Parameters.AddWithValue("address", address.ToArray());
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is byte[] content
            ? (ReadOnlyMemory<byte>?)content
            : null;
    }

    // The caller's connection and transaction, when the transaction is one this adapter can enlist in. Npgsql
    // keeps the connection of a transaction that committed or rolled back, and a command on it runs outside any
    // transaction, so the read of IsolationLevel, which throws once the transaction has ended, refuses it.
    private static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Enlist(DbTransaction transaction)
    {
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsqlTransaction)
        {
            throw new ArgumentException("The Postgres adapter enlists in NpgsqlTransaction instances only.", nameof(transaction));
        }
        _ = npgsqlTransaction.IsolationLevel;
        return (connection, npgsqlTransaction);
    }
}
