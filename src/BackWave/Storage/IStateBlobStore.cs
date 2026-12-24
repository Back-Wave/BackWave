using System.Data.Common;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IStateBlobStore</c>, exactly like
/// <see cref="IStoreFaultClassifier"/>) that keeps insert-only state blobs for a workflow. BackWave Agents
/// stores every agent state here and puts only the blob's address in a slot's Job Output, so state of any
/// size up to <see cref="StoreBounds.MaxStateBlobBytes"/> never enters the jobs table.
/// <para>
/// A blob is keyed by its workflow and a 32-byte address that the caller computes from the content. The
/// first put of an address wins and is never replaced, so a retried put is safe. There is no delete:
/// a workflow's blobs go away only when the workflow itself is deleted with its last member.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IStateBlobStore
{
    /// <summary>
    /// Stores <paramref name="content"/> under <paramref name="address"/> in the given workflow, unless a
    /// blob is already stored there. A put needs no lease and no job: any caller may put into a workflow
    /// that exists.
    /// </summary>
    /// <param name="workflowId">The workflow that owns the blob. The blob lives as long as the workflow.</param>
    /// <param name="address">The blob's address within the workflow. Exactly 32 bytes.</param>
    /// <param name="content">The bytes to store. At most <see cref="StoreBounds.MaxStateBlobBytes"/> bytes.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the put commits or rolls back with the caller's transaction, and it may
    /// target a workflow created earlier in the same transaction. The result is then provisional:
    /// <see cref="StateBlobPutResult.Stored"/> means the blob is stored only if the transaction commits.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="StateBlobPutResult.Stored"/> when this call stored the blob,
    /// <see cref="StateBlobPutResult.AlreadyPresent"/> when a blob was already stored at the address (the
    /// stored bytes are left unchanged), or <see cref="StateBlobPutResult.WorkflowNotFound"/> when the
    /// workflow does not exist (nothing is stored).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not exactly 32 bytes.</exception>
    /// <exception cref="StateBlobTooLargeException">
    /// <paramref name="content"/> is larger than <see cref="StoreBounds.MaxStateBlobBytes"/>. Nothing is stored.
    /// </exception>
    ValueTask<StateBlobPutResult> PutStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Reads the blob stored under <paramref name="address"/> in the given workflow.</summary>
    /// <param name="workflowId">The workflow that owns the blob.</param>
    /// <param name="address">The blob's address within the workflow. Exactly 32 bytes.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The stored bytes, or null when no blob is stored at the address or the workflow is gone.</returns>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not exactly 32 bytes.</exception>
    ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
        Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default);
}

/// <summary>The result of <see cref="IStateBlobStore.PutStateBlobAsync"/>.</summary>
public enum StateBlobPutResult
{
    /// <summary>This call stored the blob.</summary>
    Stored,

    /// <summary>A blob was already stored at the address. The stored bytes are unchanged.</summary>
    AlreadyPresent,

    /// <summary>The workflow does not exist. Nothing was stored.</summary>
    WorkflowNotFound,
}

/// <summary>
/// Thrown when a state blob is larger than the store's <see cref="StoreBounds.MaxStateBlobBytes"/> bound.
/// The blob is rejected, never truncated: a clipped state cannot be read back.
/// </summary>
public sealed class StateBlobTooLargeException(Guid workflowId, int actualBytes, int maxStateBlobBytes)
    : Exception(
        $"A state blob for workflow {workflowId} is {actualBytes} bytes, which exceeds the MaxStateBlobBytes " +
        $"bound of {maxStateBlobBytes}. The blob is rejected (never truncated) and nothing was stored.")
{
    /// <summary>The workflow the rejected blob was for.</summary>
    public Guid WorkflowId { get; } = workflowId;

    /// <summary>The size of the rejected blob, in bytes.</summary>
    public int ActualBytes { get; } = actualBytes;

    /// <summary>The largest blob the store accepts, in bytes.</summary>
    public int MaxStateBlobBytes { get; } = maxStateBlobBytes;
}

/// <summary>Shared argument checks for <see cref="IStateBlobStore"/> implementations.</summary>
public static class StateBlobAddress
{
    /// <summary>The exact length of a state blob address, in bytes.</summary>
    public const int Length = 32;

    /// <summary>Throws when <paramref name="address"/> is not exactly <see cref="Length"/> bytes.</summary>
    /// <param name="address">The address to check.</param>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not exactly 32 bytes.</exception>
    public static void Validate(ReadOnlyMemory<byte> address)
    {
        if (address.Length != Length)
        {
            throw new ArgumentException(
                $"A state blob address must be exactly {Length} bytes; got {address.Length}.", nameof(address));
        }
    }
}
