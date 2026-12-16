using System.Data.Common;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

public sealed partial class OracleJobStore : IStateBlobStore
{
    // The bytes of a blob that come back in the row of a get. A larger blob reads correctly through its locator,
    // at the cost of one more round trip.
    private const int StateBlobPrefetchBytes = 64 * 1024;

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
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await PutStateBlobCoreAsync(connection, ownTransaction, workflowId, address, content, cancellationToken)
            .ConfigureAwait(false);
        await FailpointAsync("state-blob-put", cancellationToken).ConfigureAwait(false);
        await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // A plain insert, with the keys as the arbiters. A concurrent put of the same key waits on the primary key
    // and then fails it. The foreign key check waits for a purge that deleted the workflow row and has not
    // committed, and fails once it has. A failed statement rolls back on its own, so a caller's transaction
    // goes on.
    private async ValueTask<StateBlobPutResult> PutStateBlobCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, ReadOnlyMemory<byte> address,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "INSERT INTO backwave.state_blobs (workflow_id, address, content) VALUES (:workflowId, :address, :content)",
            connection, transaction);
        command.Parameters.Add(Raw("workflowId", workflowId));
        command.Parameters.Add(Address("address", address));
        command.Parameters.Add(Blob("content", content));
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            return StateBlobPutResult.Stored;
        }
        catch (OracleException exception) when (IsDuplicate(exception))
        {
            return StateBlobPutResult.AlreadyPresent;
        }
        catch (OracleException exception) when (IsMissingParent(exception))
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
            "SELECT content FROM backwave.state_blobs WHERE workflow_id = :workflowId AND address = :address",
            connection);
        command.Parameters.Add(Raw("workflowId", workflowId));
        command.Parameters.Add(Address("address", address));
        await using var reader = await ExecuteLobReaderAsync(command, StateBlobPrefetchBytes, SingleRow, cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (ReadOnlyMemory<byte>?)ReadBytes(reader, 0)
            : null;
    }

    // ORA-02291: the parent key of a foreign key is not there.
    private static bool IsMissingParent(OracleException exception) => exception.Number == 2291;

    private static OracleParameter Address(string name, ReadOnlyMemory<byte> address)
        => new(name, OracleDbType.Raw) { Size = StateBlobAddress.Length, Value = address.ToArray() };

    // The caller's connection and transaction, when the transaction is one this adapter can enlist in. An
    // OracleTransaction that committed or rolled back has no connection, so this refuses it too.
    private static (OracleConnection Connection, OracleTransaction Transaction) Enlist(DbTransaction transaction)
        => transaction is OracleTransaction { Connection: { } connection } oracleTransaction
            ? (connection, oracleTransaction)
            : throw new ArgumentException("The Oracle adapter enlists in OracleTransaction instances only.", nameof(transaction));
}
