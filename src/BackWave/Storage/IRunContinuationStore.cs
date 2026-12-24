using System.Data.Common;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IRunContinuationStore</c>, like
/// <see cref="IRunIndexStore"/>) that rolls a long run over from one workflow, a segment, into the next, so no
/// workflow of a run grows without bound. BackWave Agents calls <see cref="ContinueRunAsync"/> when the run's
/// current segment passes its threshold.
/// <para>
/// A store that implements this interface also implements <see cref="IRunIndexStore"/>,
/// <see cref="IStateBlobStore"/>, <see cref="ISignalInboxStore"/>, and <see cref="IBudgetStore"/>, whose rows a
/// continuation writes or moves.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IRunContinuationStore
{
    /// <summary>
    /// Continues run <see cref="RunContinuation.RunId"/> from segment <see cref="RunContinuation.From"/> in the new
    /// segment <see cref="RunContinuation.Segment"/>, all in one transaction: it locks the old segment, creates the
    /// new one with its root members, copies the states at <see cref="RunContinuation.States"/> from the old
    /// segment, stores <see cref="RunContinuation.Output"/>, writes the new segment's index rows with
    /// <c>$run</c> = the run id, moves the old segment's unconsumed signals to it in order, and moves the run-scoped
    /// budgets of the old segment to it. A consumed or denied signal stays with the old segment, and the run's taken
    /// dedupe keys keep its key past that segment's purge. Anything but <see cref="WorkflowEnqueueResult.Ok"/> writes
    /// nothing.
    /// <para>
    /// A segment continues once. A later continuation of the same old segment, with any new segment id, returns
    /// <see cref="WorkflowEnqueueResult.DuplicateWorkflow"/>, so a run never has two live segments, also when a cancel
    /// marked the old segment after it continued. A signal posted, or a run-scoped budget set, on the old segment
    /// afterwards is stored on the run's current segment.
    /// </para>
    /// <para>
    /// A cancel mark is per segment. A mark of the old segment that commits before the continue refuses it with
    /// <see cref="WorkflowEnqueueResult.WorkflowCancelled"/>. A mark that commits after the continue marks the old
    /// segment alone: the new segment still takes appends and signals until a mark of its own.
    /// </para>
    /// </summary>
    /// <param name="continuation">What to continue, and from where.</param>
    /// <param name="now">The enqueue instant of the new segment's members.</param>
    /// <param name="transaction">
    /// Optional. When supplied, everything commits or rolls back with the caller's transaction, and the result is
    /// provisional. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is <c>false</c> rejects a
    /// non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="WorkflowEnqueueResult.Ok"/> when the run continued;
    /// <see cref="WorkflowEnqueueResult.WorkflowNotFound"/> when the old segment does not exist;
    /// <see cref="WorkflowEnqueueResult.DuplicateWorkflow"/> when it continued before or the new segment exists;
    /// <see cref="WorkflowEnqueueResult.WorkflowCancelled"/> when it was cancelled;
    /// else the reason the new segment was rejected.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="continuation"/> or one of its lists is null.</exception>
    /// <exception cref="ArgumentException">
    /// The new segment is an append, an address is not 32 bytes, an attribute is null, the old segment is not a
    /// segment of the run (it has no <c>$run</c> row with the run id), the old segment holds no state at one of
    /// <see cref="RunContinuation.States"/>, or <paramref name="transaction"/> is not a transaction of this store.
    /// Nothing is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes.
    /// </exception>
    /// <exception cref="StateBlobTooLargeException">
    /// <see cref="RunContinuation.Output"/> is larger than <see cref="StoreBounds.MaxStateBlobBytes"/>. Nothing is written.
    /// </exception>
    ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
        RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default);
}

/// <summary>One roll-over of a run into a new segment (see <see cref="IRunContinuationStore.ContinueRunAsync"/>).</summary>
public sealed record RunContinuation
{
    /// <summary>The run. Every segment of it has the index row <c>$run</c> = this id in <c>"D"</c> format.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The run's current segment, which the run leaves.</summary>
    public required Guid From { get; init; }

    /// <summary>The new segment with its root members. Must not be an append.</summary>
    public required WorkflowDefinition Segment { get; init; }

    /// <summary>The new segment's index rows. The store adds <c>$run</c> = <see cref="RunId"/>.</summary>
    public required IReadOnlyCollection<RunAttribute> Attributes { get; init; }

    /// <summary>The addresses of the states the run goes on with, each 32 bytes, copied from <see cref="From"/>.</summary>
    public required IReadOnlyList<ReadOnlyMemory<byte>> States { get; init; }

    /// <summary>The address <see cref="Output"/> is stored at in the new segment. Exactly 32 bytes.</summary>
    public required ReadOnlyMemory<byte> OutputAddress { get; init; }

    /// <summary>
    /// The output the new segment goes on from, stored as a state blob so it does not depend on the old segment's
    /// retention. At most <see cref="StoreBounds.MaxStateBlobBytes"/> bytes.
    /// </summary>
    public required ReadOnlyMemory<byte> Output { get; init; }
}
