using Microsoft.Extensions.Logging;

namespace BackWave.Hosting;

// The Hosting Shell's own source-generated [LoggerMessage] catalog for its operational fault sites - the
// worker-group fail-stop and the observer-pump fault paths that were previously ad-hoc ILogger calls.
// Folding them here (rather than into the Core BackWave lifecycle catalog) keeps the shared lifecycle
// vocabulary in Core and the Hosting-only operational messages next to the pumps that raise them. The
// [LoggerMessage] generator guards each call on IsEnabled, so a disabled level formats nothing; parameter
// names are snake_case so the generator maps them to the same-named template placeholders.
internal static partial class HostingLog
{
    // invariant_trigger is the InvariantTrigger member name when a named check raised the halt, and
    // UnclassifiedTrigger when the group stopped on a fault no check named (the negative catch-all). It
    // is the same stable id BackWaveHealth's HaltState carries and the backwave.invariant.trigger metric
    // tag emits, so the halt log and the health report never disagree about why a group stopped.
    [LoggerMessage(EventId = 2001, Level = LogLevel.Critical,
        Message = "BackWave Worker Group '{worker_group}' fail-stopped ({invariant_trigger}). The group is halted.")]
    internal static partial void WorkerGroupFailStopped(
        ILogger logger, string worker_group, string invariant_trigger, Exception exception);

    // The value 2001 carries when the halting fault matched no named check: today's negative catch-all
    // still halts, and it needs a trigger value that cannot be mistaken for an InvariantTrigger member.
    internal const string UnclassifiedTrigger = "unclassified";

    // The Degrade counterpart of 2001, at group altitude: a named check tripped, the site took its
    // benign branch, and the group keeps claiming and executing. Warning, not Critical - nothing stopped.
    // "Degraded" here is the invariant sense and NOT BackWaveHealth's: that one means a store fault the
    // pump retries, it is reported only from the pump's store-fault catches, and it is what turns the health probe
    // amber. This log never touches the probe, so a group that emits 2003 still reads Healthy.
    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning,
        Message = "BackWave Worker Group '{worker_group}' tripped invariant '{invariant_trigger}': {detail}. "
            + "The group keeps running, degraded.")]
    internal static partial void WorkerGroupDegradedByInvariant(
        ILogger logger, string worker_group, string invariant_trigger, string detail);

    // The opt-in counterpart of 2001 for a store fault no classifier recognized as transient. Its own id,
    // not 1301, so an operator can tell a fault the group chose to ride out from a provider-marked blip:
    // a stream of 2005 on every poll is what a store defect looks like once it no longer halts the group.
    [LoggerMessage(EventId = 2005, Level = LogLevel.Warning,
        Message = "BackWave Worker Group '{worker_group}' hit a store fault not classified as transient. "
            + "UnclassifiedStoreFaults is Degrade, so the group keeps running, degraded, and retries on the next poll.")]
    internal static partial void UnclassifiedStoreFaultDegraded(ILogger logger, string worker_group, Exception exception);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Warning,
        Message = "BackWave Worker Group '{worker_group}' claims up to {group_claim} jobs per poll (MaxClaimBatch "
            + "{max_claim_batch}, PoolSize {pool_size}), but the store returns at most {store_max_claim_batch} jobs "
            + "per claim (StoreBounds.MaxClaimBatch). To claim {group_claim}, set Bounds.MaxClaimBatch in the store "
            + "options to {group_claim} or more, if the store accepts that value. To silence this warning, set the "
            + "group's MaxClaimBatch to {store_max_claim_batch} or less.")]
    internal static partial void ClaimBatchAboveStoreBound(
        ILogger logger, string worker_group, int group_claim, int max_claim_batch, int pool_size,
        int store_max_claim_batch);

    // Debug, because the group is stopping cleanly: the stop cancelled a store call and the store reported a
    // provider error, as the fault itself or inside its cancellation. Logged so a real fault that lands at the
    // same moment still leaves a trace.
    [LoggerMessage(EventId = 2007, Level = LogLevel.Debug,
        Message = "BackWave Worker Group '{worker_group}' is stopping, and the stop cut a store call short.")]
    internal static partial void StopCutStoreCallShort(ILogger logger, string worker_group, Exception exception);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error,
        Message = "BackWave Worker Group '{worker_group}' job {job_id} produced a Job Output of {actual_bytes} bytes, "
            + "which exceeds the store's {max_output_bytes}-byte bound; the attempt fails with no retry, so the job ends "
            + "Dead-Lettered, or Cancelled if a cancel is pending. The group keeps running. Store a reference (id, "
            + "blob key) instead of the data itself.")]
    internal static partial void JobOutputRejected(
        ILogger logger, string worker_group, Guid job_id, int actual_bytes, int max_output_bytes);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Error,
        Message = "BackWave Worker Group '{worker_group}' job {job_id} added a Job Tag with a {key_length}-character key "
            + "and a {value_length}-character value, which exceeds the store's MaxTagKeyLength {max_tag_key_length} / "
            + "MaxTagValueLength {max_tag_value_length} bound; the attempt fails with no retry, so the job ends "
            + "Dead-Lettered, or Cancelled if a cancel is pending. The group keeps running. Tags are rejected, never "
            + "truncated.")]
    internal static partial void JobTagRejected(
        ILogger logger, string worker_group, Guid job_id, int key_length, int value_length,
        int max_tag_key_length, int max_tag_value_length);

    [LoggerMessage(EventId = 2101, Level = LogLevel.Error,
        Message = "BackWave Observer dispatch pump faulted on a non-cancellation error; the pump is stopping. "
            + "The cursor Lease will lapse and another node re-claims; the host keeps serving.")]
    internal static partial void ObserverPumpFaulted(ILogger logger, Exception exception);

    // Debug, because the pump is stopping and the cursor Lease lapses either way. Logged so a real fault that
    // lands at the same moment still leaves a trace.
    [LoggerMessage(EventId = 2107, Level = LogLevel.Debug,
        Message = "BackWave Observer dispatch pump is stopping, and a fault arrived during the stop.")]
    internal static partial void ObserverPumpFaultedWhileStopping(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Warning,
        Message = "BackWave Observer '{observer_id}' claim faulted; releasing and re-claiming next poll.")]
    internal static partial void ObserverClaimFaulted(ILogger logger, string observer_id, Exception exception);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Warning,
        Message = "BackWave Observer '{observer_id}' report faulted; cursor stands, redelivers on the next claim.")]
    internal static partial void ObserverReportFaulted(ILogger logger, string observer_id, Exception exception);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Warning,
        Message = "BackWave Observer '{observer_id}' callback faulted; recording the delivery as failed.")]
    internal static partial void ObserverCallbackFaulted(ILogger logger, string observer_id, Exception exception);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Error,
        Message = "BackWave Observer '{observer_id}' callback did not complete within the {delivery_timeout} delivery "
            + "timeout and ignored its cancellation token; recording the delivery as failed and proceeding. The "
            + "callback task is leaked (it will be observed in the background) - make the observer honor its "
            + "CancellationToken.")]
    internal static partial void ObserverCallbackTimedOut(ILogger logger, string observer_id, TimeSpan delivery_timeout);

    [LoggerMessage(EventId = 2106, Level = LogLevel.Error,
        Message = "BackWave Observer '{observer_id}' leaked (timed-out) callback later faulted; the delivery was already "
            + "recorded failed. Swallowed to keep it from surfacing as an unobserved task exception.")]
    internal static partial void ObserverLeakedCallbackFaulted(ILogger logger, string observer_id, Exception exception);

    [LoggerMessage(EventId = 2201, Level = LogLevel.Warning,
        Message = "BackWave could not write this process's Pump statuses to the store; it retries on the next write. "
            + "Until a write succeeds, other nodes see these Pumps' rows age and then read them as stale.")]
    internal static partial void PumpStatusWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2202, Level = LogLevel.Information,
        Message = "BackWave wrote this process's Pump statuses to the store again.")]
    internal static partial void PumpStatusWriteRecovered(ILogger logger);
}
