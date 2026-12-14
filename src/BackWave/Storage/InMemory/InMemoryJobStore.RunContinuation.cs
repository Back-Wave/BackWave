using System.Data.Common;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IRunContinuationStore
{
    /// <inheritdoc/>
    public ValueTask<WorkflowEnqueueResult> ContinueRunAsync(
        RunContinuation continuation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
