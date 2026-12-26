using System.Collections.Concurrent;
using System.Data.Common;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Storage;

namespace BackWave.Hosting.Tests;

/// <summary>A transient store fault, flagged through <see cref="DbException.IsTransient"/> as most providers flag one.</summary>
public sealed class TransientStoreException() : DbException("forced transient store fault")
{
    public override bool IsTransient => true;
}

/// <summary>
/// What SqlClient throws for a command cancelled mid-execute: a provider fault that is not transient, and not an
/// <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class CancelledCommandException() : DbException("Operation cancelled by user.");

/// <summary>A store fault that is not transient, raised with no stop under way.</summary>
public sealed class TerminalStoreException(string operation) : DbException($"forced terminal store fault ({operation})");

/// <summary>Wraps the In-Memory Store to force invariant violations on demand.</summary>
public sealed class FaultableStore(IJobStore inner) : IJobStore, IWakeUpHintSource, IStoreFaultClassifier
{
    private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<string>? _onHint;
    private int _transientClaimFaults;
    private int _unclassifiedClaimFaults;
    private int _unclassifiedHeartbeatFaults;
    private int _unclassifiedReportFaults;
    private int _unclassifiedMaintenanceFaults;
    private int _renewingHeartbeats;
    private int _expireLeasesCalls;
    private readonly TaskCompletionSource _hangingClaimEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _hangingClaimCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _relinquishCalls;
    private int _misattributeObserverReports;
    private int _reportOutcomesCalls;
    private int _rowsSettledBeforeRejection;

    private readonly ConcurrentQueue<IReadOnlyList<PumpStatus>> _pumpStatusWrites = new();
    private int _landedPumpStatusWrites;

    /// <summary>Every Pump Status write that reached this store, failed ones included, in arrival order.</summary>
    public IReadOnlyList<IReadOnlyList<PumpStatus>> PumpStatusWrites => [.. _pumpStatusWrites];

    /// <summary>How many Pump Status writes the inner store has applied.</summary>
    public int LandedPumpStatusWrites => Volatile.Read(ref _landedPumpStatusWrites);

    /// <summary>Pump Status writes throw, and touch nothing else.</summary>
    public bool FailPumpStatusWrites { get; set; }

    /// <summary>
    /// Pump Status writes wait until their token is cancelled and then throw a fault that is not an
    /// <see cref="OperationCanceledException"/>, the way SqlClient reports a command cancelled mid-execute.
    /// </summary>
    public bool PumpStatusWritesFaultOnCancellation { get; set; }

    /// <summary>
    /// Calls to the store operation of this name wait inside the store until their token is cancelled and
    /// then throw the exception <see cref="ParkedCallFault"/> makes. One of "claim", "heartbeat", "expire leases",
    /// "purge terminal", "count jobs" or "observer claim".
    /// </summary>
    public string? ParkedOperation { get; set; }

    /// <summary>
    /// What a parked call throws once its token is cancelled. By default a <see cref="CancelledCommandException"/>;
    /// a test sets another shape, such as SQLite's busy wait: a cancellation over a transient fault.
    /// </summary>
    public Func<CancellationToken, Exception> ParkedCallFault { get; set; } = _ => new CancelledCommandException();

    private readonly TaskCompletionSource _parkedCallEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _parkedCallFaulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the first call to <see cref="ParkedOperation"/> is inside the store.</summary>
    public Task ParkedCallEntered => _parkedCallEntered.Task;

    /// <summary>Completes as a parked call throws, which is after its token was cancelled.</summary>
    public Task ParkedCallFaulted => _parkedCallFaulted.Task;

    private bool Parks(string operation) => ParkedOperation == operation;

    // Walks the inner exceptions, as the SQLite adapter's classifier does.
    public bool IsTransientFault(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TransientStoreException)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<T> FaultOnCancellationAsync<T>(CancellationToken cancellationToken)
    {
        _parkedCallEntered.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _parkedCallFaulted.TrySetResult();
        throw ParkedCallFault(cancellationToken);
    }

    /// <summary>
    /// Schedule lists wait inside the store until <see cref="ReleaseScheduleLists"/>, ignoring their token, so
    /// a test can keep the pump busy inside one step while the stop and a lane's answer arrive.
    /// </summary>
    public bool HoldScheduleLists { get; set; }

    private readonly TaskCompletionSource _heldScheduleListEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _scheduleListsReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task HeldScheduleListEntered => _heldScheduleListEntered.Task;

    public void ReleaseScheduleLists() => _scheduleListsReleased.TrySetResult();

    private readonly TaskCompletionSource _countEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the first queue-depth count is inside the store.</summary>
    public Task CountEntered => _countEntered.Task;

    /// <summary>The next N queue-depth counts throw an unclassified fault, then recover.</summary>
    public int CountFaults
    {
        get => Volatile.Read(ref _countFaults);
        set => Volatile.Write(ref _countFaults, value);
    }

    private int _countFaults;

    public enum HungWriteEnding { TimesOut, LandsLate }

    public HungWriteEnding? HangNextPumpStatusWrite { get; set; }

    private readonly TaskCompletionSource _hungPumpStatusWriteReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _hungPumpStatusWriteLanded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseHungPumpStatusWrite() => _hungPumpStatusWriteReleased.TrySetResult();

    public Task HungPumpStatusWriteLanded => _hungPumpStatusWriteLanded.Task;

    /// <summary>Claims from this Queue throw — the targeted fail-stop trigger.</summary>
    public string? PoisonedQueue { get; set; }

    /// <summary>Claims throw a named invariant violation carrying this trigger - the classified fail-stop.</summary>
    public InvariantTrigger? ClaimInvariant { get; set; }

    /// <summary>Every operation throws — a node-wide fail-stop trigger.</summary>
    public bool FailEverything { get; set; }

    /// <summary>The shutdown hand-back throws - the unreachable-store-at-shutdown trigger.</summary>
    public bool FailRelinquish { get; set; }

    /// <summary>
    /// The shutdown hand-back throws a named invariant violation carrying this trigger - what every real
    /// adapter does when its relinquish path proves an impossible state (a dangling gating edge, a row
    /// count no legal write produces).
    /// </summary>
    public InvariantTrigger? RelinquishInvariant { get; set; }

    /// <summary>
    /// The shutdown hand-back waits this long inside the store before it does the work. A slow store
    /// rather than a broken one, which is the shape the hand-back's own budget is written against.
    /// </summary>
    public TimeSpan RelinquishDelay { get; set; }

    /// <summary>How many times the shutdown hand-back reached the store.</summary>
    public int RelinquishCalls => Volatile.Read(ref _relinquishCalls);

    /// <summary>When the shutdown hand-back FIRST reached the store, so a test can order it against its handlers.</summary>
    public DateTimeOffset? RelinquishedAt { get; private set; }

    /// <summary>
    /// Whether the hand-back's token was already cancelled when it FIRST reached the store. The reserve
    /// slice exists so a hand-back that follows an overrun drain still meets a live token here.
    /// </summary>
    public bool? RelinquishTokenCancelledAtEntry { get; private set; }

    /// <summary>Claims hand back their jobs rewritten into this state - the malformed-claim trigger.</summary>
    public JobState? RewriteClaimedState { get; set; }

    /// <summary>
    /// A non-empty claim is padded out to <c>MaxJobs + this</c> rows by cloning the first claimed job under
    /// fresh ids - the over-claim trigger.
    /// </summary>
    public int? OverClaimBy { get; set; }

    /// <summary>Batched outcome reports come back with this many trailing rows dropped - the short-answer trigger.</summary>
    public int? DropOutcomeResults { get; set; }

    /// <summary>Batched heartbeats come back with this many trailing rows dropped - the short-answer trigger.</summary>
    public int? DropHeartbeatResults { get; set; }

    /// <summary>Workflow reads come back empty - the member-without-its-workflow trigger.</summary>
    public bool HideWorkflows { get; set; }

    /// <summary>Batched outcome reports come back rewritten to StaleLease - the fenced-out-write trigger.</summary>
    public bool FenceOutOutcomes { get; set; }

    /// <summary>
    /// Outcome writes wait inside the store until <see cref="ReleaseOutcomeWrites"/> or until their token
    /// is cancelled, as a real store's write does when it is cancelled before it commits.
    /// </summary>
    public bool HoldOutcomeWrites { get; set; }

    private readonly TaskCompletionSource _heldOutcomeWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _outcomeWritesReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task HeldOutcomeWriteEntered => _heldOutcomeWriteEntered.Task;

    public void ReleaseOutcomeWrites() => _outcomeWritesReleased.TrySetResult();

    /// <summary>
    /// Claims wait inside the store until <see cref="ReleaseClaims"/>, then lease what is due. They ignore
    /// their token, as a claim that commits before its cancellation reaches the store does.
    /// </summary>
    public bool HoldClaims { get; set; }

    private readonly TaskCompletionSource _heldClaimEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _claimsReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task HeldClaimEntered => _heldClaimEntered.Task;

    public void ReleaseClaims() => _claimsReleased.TrySetResult();

    public DateTimeOffset? LastClaimAt { get; private set; }

    /// <summary>
    /// The next N observer reports reach the store under a worker id that never held the claim, so the
    /// store's own claim-lease fence refuses them - the observer-report-fence trigger, raised by the real
    /// fence rather than a rewritten answer.
    /// </summary>
    public int MisattributeObserverReports
    {
        get => Volatile.Read(ref _misattributeObserverReports);
        set => Volatile.Write(ref _misattributeObserverReports, value);
    }

    /// <summary>What the pump said it believed about its claim lease on its most recent observer report.</summary>
    public DateTimeOffset? LastObserverReportBelief { get; private set; }

    /// <summary>The next N claims throw a transient store fault, then recover — the degraded-then-healthy trigger.</summary>
    public int TransientClaimFaults
    {
        get => Volatile.Read(ref _transientClaimFaults);
        set => Volatile.Write(ref _transientClaimFaults, value);
    }

    /// <summary>
    /// The next N claims throw an exception no classifier treats as transient, then recover - the provider
    /// fault a database failover can raise that only <see cref="WorkerGroupOptions.UnclassifiedStoreFaults"/> rides out.
    /// </summary>
    public int UnclassifiedClaimFaults
    {
        get => Volatile.Read(ref _unclassifiedClaimFaults);
        set => Volatile.Write(ref _unclassifiedClaimFaults, value);
    }

    /// <summary>The next N heartbeats carrying at least one job throw an unclassified fault, then recover.</summary>
    public int UnclassifiedHeartbeatFaults
    {
        get => Volatile.Read(ref _unclassifiedHeartbeatFaults);
        set => Volatile.Write(ref _unclassifiedHeartbeatFaults, value);
    }

    /// <summary>The next N outcome reports throw an unclassified fault, then recover.</summary>
    public int UnclassifiedReportFaults
    {
        get => Volatile.Read(ref _unclassifiedReportFaults);
        set => Volatile.Write(ref _unclassifiedReportFaults, value);
    }

    /// <summary>
    /// The maintenance store call that <see cref="UnclassifiedMaintenanceFaults"/> targets: one of
    /// "expire leases", "purge terminal", "list schedules", or "mint due".
    /// </summary>
    public string? UnclassifiedMaintenanceOperation { get; set; }

    /// <summary>The next N calls of <see cref="UnclassifiedMaintenanceOperation"/> throw an unclassified fault, then recover.</summary>
    public int UnclassifiedMaintenanceFaults
    {
        get => Volatile.Read(ref _unclassifiedMaintenanceFaults);
        set => Volatile.Write(ref _unclassifiedMaintenanceFaults, value);
    }

    /// <summary>Every retention sweep of this class throws a transient store fault.</summary>
    public TerminalStateClass? TransientPurgeFaults { get; set; }

    private readonly ConcurrentDictionary<TerminalStateClass, int> _purgeCalls = new();

    /// <summary>How many retention sweeps of this class reached the store, faulted ones included.</summary>
    public int PurgeCalls(TerminalStateClass stateClass) => _purgeCalls.GetValueOrDefault(stateClass);

    /// <summary>How many heartbeats carrying at least one job came back with every Lease renewed.</summary>
    public int RenewingHeartbeats => Volatile.Read(ref _renewingHeartbeats);

    /// <summary>How many lease-expiry sweeps reached the store, one per maintenance pass of a poll.</summary>
    public int ExpireLeasesCalls => Volatile.Read(ref _expireLeasesCalls);

    /// <summary>
    /// Claims wait inside the store until their token is cancelled, so a host stop meets the
    /// cancellation from inside a store call - the shape the clean-stop exclusion is written against.
    /// </summary>
    public bool ClaimsHangUntilCancelled { get; set; }

    /// <summary>Completes when the first hanging claim is inside the store.</summary>
    public Task HangingClaimEntered => _hangingClaimEntered.Task;

    /// <summary>Completes when a hanging claim's token is cancelled.</summary>
    public Task HangingClaimCancelled => _hangingClaimCancelled.Task;

    private void ThrowIfMaintenanceArmed(string operation)
    {
        if (UnclassifiedMaintenanceOperation == operation)
        {
            ThrowUnclassifiedWhileArmed(ref _unclassifiedMaintenanceFaults, operation);
        }
    }

    /// <summary>
    /// Armed unclassified faults throw <see cref="TerminalStoreException"/>, the shape a real adapter raises,
    /// in place of an <see cref="InvalidOperationException"/>.
    /// </summary>
    public bool UnclassifiedFaultsAreProviderFaults { get; set; }

    private void ThrowUnclassifiedWhileArmed(ref int remaining, string operation)
    {
        if (Volatile.Read(ref remaining) > 0 && Interlocked.Decrement(ref remaining) >= 0)
        {
            throw UnclassifiedFaultsAreProviderFaults
                ? new TerminalStoreException(operation)
                : new InvalidOperationException($"forced unclassified store fault ({operation})");
        }
    }

    /// <summary>
    /// Wakes the subscribed pump for this Queue, as an adapter's Wake-Up Hint would. A test that must keep
    /// every poll tick out of the window it exercises sets a long poll interval and claims through this.
    /// <para>
    /// The host starts the pump on a thread-pool thread, so the pump can subscribe after the host's
    /// StartAsync returns. This waits for that subscription before it sends the hint.
    /// </para>
    /// </summary>
    public async Task WakeAsync(string queue)
    {
        await _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var onHint = Volatile.Read(ref _onHint)
            ?? throw new InvalidOperationException("The pump's Wake-Up Hint subscription is already disposed.");
        onHint(queue);
    }

    public Task<IAsyncDisposable> SubscribeAsync(Action<string> onHint, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _onHint, onHint);
        _subscribed.TrySetResult();
        return Task.FromResult<IAsyncDisposable>(new HintSubscription(this));
    }

    private sealed class HintSubscription(FaultableStore store) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref store._onHint, null);
            return ValueTask.CompletedTask;
        }
    }

    private void ThrowIfFailing()
    {
        if (FailEverything)
        {
            throw new InvalidOperationException("forced invariant violation (FailEverything)");
        }
    }

    public bool SupportsTransactionalEnqueue => inner.SupportsTransactionalEnqueue;

    public ValueTask<EnqueueResult> EnqueueAsync(
        NewJob job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ThrowIfFailing();
        return inner.EnqueueAsync(job, now, transaction, cancellationToken);
    }

    public ValueTask<IReadOnlyList<JobRecord>> ClaimAsync(ClaimRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfFailing();
        if (ClaimInvariant is { } tripped)
        {
            throw Invariant.Halt(tripped, "forced named invariant violation on claim");
        }
        if (PoisonedQueue is { } poisoned && request.Queues.Contains(poisoned))
        {
            throw new InvalidOperationException($"forced invariant violation (claim on '{poisoned}')");
        }
        ThrowUnclassifiedWhileArmed(ref _unclassifiedClaimFaults, "claim");
        if (Interlocked.Decrement(ref _transientClaimFaults) >= 0)
        {
            throw new TransientStoreException();
        }
        if (ClaimsHangUntilCancelled)
        {
            return HangUntilCancelledAsync(cancellationToken);
        }
        if (Parks("claim"))
        {
            return new(FaultOnCancellationAsync<IReadOnlyList<JobRecord>>(cancellationToken));
        }
        if (HoldClaims && !_claimsReleased.Task.IsCompleted)
        {
            return HoldThenClaimAsync(request);
        }
        LastClaimAt = DateTimeOffset.UtcNow;
        if (RewriteClaimedState is null && OverClaimBy is null)
        {
            return inner.ClaimAsync(request, cancellationToken);
        }
        return MalformClaimAsync(request, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<JobRecord>> HoldThenClaimAsync(ClaimRequest request)
    {
        _heldClaimEntered.TrySetResult();
        await _claimsReleased.Task.ConfigureAwait(false);
        LastClaimAt = DateTimeOffset.UtcNow;
        return await inner.ClaimAsync(request, CancellationToken.None).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<JobRecord>> HangUntilCancelledAsync(CancellationToken cancellationToken)
    {
        _hangingClaimEntered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _hangingClaimCancelled.TrySetResult();
            throw;
        }
        return [];
    }

    private async ValueTask<IReadOnlyList<JobRecord>> MalformClaimAsync(
        ClaimRequest request, CancellationToken cancellationToken)
    {
        var claimed = await inner.ClaimAsync(request, cancellationToken).ConfigureAwait(false);
        if (claimed.Count == 0)
        {
            return claimed;
        }

        var jobs = RewriteClaimedState is { } state
            ? [.. claimed.Select(job => job with { State = state })]
            : claimed.ToList();
        if (OverClaimBy is { } extra)
        {
            while (jobs.Count < request.MaxJobs + extra)
            {
                jobs.Add(jobs[0] with { JobId = Guid.NewGuid() });
            }
        }
        return jobs;
    }

    public ValueTask<OutcomeResult> ReportOutcomeAsync(
        Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now,
        string? failureDetail = null,
        JobTags? addedTags = null,
        ReadOnlyMemory<byte>? output = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfFailing();
        return inner.ReportOutcomeAsync(jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken);
    }

    /// <summary>
    /// When set, mirrors the adapters' batch Job Output pre-scan: an over-cap row rejects the WHOLE batch
    /// before any row is written. The In-Memory Store now pre-scans too, so this cap is for a test that
    /// needs the shape without the store's own bounds - a cap the store does not know about.
    /// </summary>
    public int? BatchOutputCap { get; set; }

    /// <summary>
    /// The other store shape: rows are applied ONE AT A TIME, so an over-cap row rejects the batch only
    /// after every row ahead of it is already settled. That is what the Shell's re-apply meets in the
    /// wild - rows the store has already written, which fence out as StaleLease on the second pass.
    /// </summary>
    public int? RowOutputCap { get; set; }

    /// <summary>How many batched outcome reports reached the store - one per re-apply pass.</summary>
    public int ReportOutcomesCalls => Volatile.Read(ref _reportOutcomesCalls);

    /// <summary>When the LAST batched outcome report reached the store, so a test can order the buffer
    /// flush against the relinquish that follows it.</summary>
    public DateTimeOffset? LastOutcomeReportAt { get; private set; }

    /// <summary>
    /// How many rows the <see cref="RowOutputCap"/> rejection had already settled when it threw, so a test
    /// can prove it exercised the settled-rows-ahead shape rather than passing on the trivial one.
    /// </summary>
    public int RowsSettledBeforeRejection => Volatile.Read(ref _rowsSettledBeforeRejection);

    /// <summary>
    /// When set, the next batched outcome report is applied and then throws a transient fault, as a connection that
    /// drops after its commit does.
    /// </summary>
    public bool CommitNextOutcomesThenThrow
    {
        get => Volatile.Read(ref _commitNextOutcomesThenThrow) == 1;
        set => Volatile.Write(ref _commitNextOutcomesThenThrow, value ? 1 : 0);
    }

    private int _commitNextOutcomesThenThrow;

    public ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (HoldOutcomeWrites && !_outcomeWritesReleased.Task.IsCompleted)
        {
            return HoldThenReportOutcomesAsync(batch, now, cancellationToken);
        }
        Interlocked.Increment(ref _reportOutcomesCalls);
        LastOutcomeReportAt = DateTimeOffset.UtcNow;
        ThrowIfFailing();
        ThrowUnclassifiedWhileArmed(ref _unclassifiedReportFaults, "report outcomes");
        if (BatchOutputCap is { } cap)
        {
            foreach (var row in batch)
            {
                if (row.Outcome is JobOutcome.Success && row.Output is { } blob && blob.Length > cap)
                {
                    throw new JobOutputTooLargeException(row.JobId, blob.Length, cap);
                }
            }
        }
        if (RowOutputCap is { } rowCap)
        {
            return ApplyRowByRowAsync(batch, now, rowCap, cancellationToken);
        }
        if (Interlocked.Exchange(ref _commitNextOutcomesThenThrow, 0) == 1)
        {
            return CommitThenThrowAsync(batch, now, cancellationToken);
        }
        if (DropOutcomeResults is null && !FenceOutOutcomes)
        {
            return inner.ReportOutcomesAsync(batch, now, cancellationToken);
        }
        return MalformOutcomesAsync(batch, now, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> CommitThenThrowAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await inner.ReportOutcomesAsync(batch, now, cancellationToken).ConfigureAwait(false);
        throw new TransientStoreException();
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> HoldThenReportOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _heldOutcomeWriteEntered.TrySetResult();
        await _outcomeWritesReleased.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await ReportOutcomesAsync(batch, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> MalformOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var results = await inner.ReportOutcomesAsync(batch, now, cancellationToken).ConfigureAwait(false);
        if (FenceOutOutcomes)
        {
            results = [.. results.Select(row => row with { Result = OutcomeResult.StaleLease })];
        }
        if (DropOutcomeResults is { } dropped)
        {
            results = [.. results.Take(Math.Max(0, results.Count - dropped))];
        }
        return results;
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> ApplyRowByRowAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, int cap, CancellationToken cancellationToken)
    {
        var results = new List<OutcomeReportResult>(batch.Count);
        foreach (var row in batch)
        {
            if (row.Outcome is JobOutcome.Success && row.Output is { } blob && blob.Length > cap)
            {
                Volatile.Write(ref _rowsSettledBeforeRejection, results.Count);
                throw new JobOutputTooLargeException(row.JobId, blob.Length, cap);
            }
            results.AddRange(
                await inner.ReportOutcomesAsync([row], now, cancellationToken).ConfigureAwait(false));
        }
        return results;
    }

    public ValueTask<ReadOnlyMemory<byte>?> GetJobOutputAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.GetJobOutputAsync(jobId, cancellationToken);

    public ValueTask<IReadOnlyList<HeartbeatResult>> HeartbeatAsync(
        string workerId, IReadOnlyList<Guid> jobIds, TimeSpan leaseDuration, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ThrowIfFailing();
        if (jobIds.Count > 0)
        {
            ThrowUnclassifiedWhileArmed(ref _unclassifiedHeartbeatFaults, "heartbeat");
            if (Parks("heartbeat"))
            {
                return new(FaultOnCancellationAsync<IReadOnlyList<HeartbeatResult>>(cancellationToken));
            }
        }
        if (DropHeartbeatResults is null)
        {
            return CountRenewingHeartbeatAsync(workerId, jobIds, leaseDuration, now, cancellationToken);
        }
        return MalformHeartbeatAsync(workerId, jobIds, leaseDuration, now, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<HeartbeatResult>> CountRenewingHeartbeatAsync(
        string workerId, IReadOnlyList<Guid> jobIds, TimeSpan leaseDuration, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var results = await inner
            .HeartbeatAsync(workerId, jobIds, leaseDuration, now, cancellationToken).ConfigureAwait(false);
        if (jobIds.Count > 0 && results.All(r => r.Renewed))
        {
            Interlocked.Increment(ref _renewingHeartbeats);
        }
        return results;
    }

    private async ValueTask<IReadOnlyList<HeartbeatResult>> MalformHeartbeatAsync(
        string workerId, IReadOnlyList<Guid> jobIds, TimeSpan leaseDuration, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var results = await inner
            .HeartbeatAsync(workerId, jobIds, leaseDuration, now, cancellationToken).ConfigureAwait(false);
        var dropped = DropHeartbeatResults ?? 0;
        return [.. results.Take(Math.Max(0, results.Count - dropped))];
    }

    public ValueTask<int> ExpireLeasesAsync(
        DateTimeOffset now, int maxJobs, IReadOnlyList<string> queues, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _expireLeasesCalls);
        ThrowIfFailing();
        ThrowIfMaintenanceArmed("expire leases");
        if (Parks("expire leases"))
        {
            return new(FaultOnCancellationAsync<int>(cancellationToken));
        }
        return inner.ExpireLeasesAsync(now, maxJobs, queues, disposition, cancellationToken);
    }

    public ValueTask<int> RelinquishLeasesAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _relinquishCalls) == 1)
        {
            RelinquishedAt = DateTimeOffset.UtcNow;
            RelinquishTokenCancelledAtEntry = cancellationToken.IsCancellationRequested;
        }
        ThrowIfFailing();
        if (RelinquishInvariant is { } tripped)
        {
            throw Invariant.Halt(tripped, "forced named invariant violation on relinquish");
        }
        if (FailRelinquish)
        {
            throw new InvalidOperationException("forced hand-back failure (FailRelinquish)");
        }
        if (RelinquishDelay > TimeSpan.Zero)
        {
            return SlowRelinquishAsync(workerId, now, disposition, cancellationToken);
        }
        return inner.RelinquishLeasesAsync(workerId, now, disposition, cancellationToken);
    }

    // The wait honors the token, as every real adapter's command does. A hand-back that runs out of
    // budget therefore meets the cancellation from INSIDE the store, which is where it meets it in the
    // wild - not at the call site, and not before the store was ever reached.
    private async ValueTask<int> SlowRelinquishAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition, CancellationToken cancellationToken)
    {
        await Task.Delay(RelinquishDelay, cancellationToken).ConfigureAwait(false);
        return await inner
            .RelinquishLeasesAsync(workerId, now, disposition, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<CancelResult> CancelJobAsync(
        Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.CancelJobAsync(jobId, actor, now, cancellationToken);

    public ValueTask<RequeueResult> RequeueAsync(
        Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.RequeueAsync(jobId, actor, now, cancellationToken);

    public ValueTask<RescheduleResult> RescheduleAsync(
        Guid jobId, DateTimeOffset dueTime, string actor, DateTimeOffset now,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => inner.RescheduleAsync(jobId, dueTime, actor, now, transaction, cancellationToken);

    public ValueTask PauseQueueAsync(
        string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.PauseQueueAsync(queue, actor, now, cancellationToken);

    public ValueTask ResumeQueueAsync(
        string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.ResumeQueueAsync(queue, actor, now, cancellationToken);

    public ValueTask<TriggerScheduleResult> TriggerScheduleNowAsync(
        string scheduleId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.TriggerScheduleNowAsync(scheduleId, actor, now, cancellationToken);

    public ValueTask<IReadOnlyList<OperatorAuditRecord>> ListAuditRecordsAsync(
        string target, CancellationToken cancellationToken = default)
        => inner.ListAuditRecordsAsync(target, cancellationToken);

    public ValueTask UpsertScheduleAsync(ScheduleRecord schedule, CancellationToken cancellationToken = default)
        => inner.UpsertScheduleAsync(schedule, cancellationToken);

    public ValueTask RemoveScheduleAsync(string scheduleId, CancellationToken cancellationToken = default)
        => inner.RemoveScheduleAsync(scheduleId, cancellationToken);

    public ValueTask<IReadOnlyList<ScheduleSnapshot>> ListSchedulesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfFailing();
        ThrowIfMaintenanceArmed("list schedules");
        if (HoldScheduleLists)
        {
            return HoldThenListSchedulesAsync();
        }
        return inner.ListSchedulesAsync(cancellationToken);
    }

    private async ValueTask<IReadOnlyList<ScheduleSnapshot>> HoldThenListSchedulesAsync()
    {
        _heldScheduleListEntered.TrySetResult();
        await _scheduleListsReleased.Task.ConfigureAwait(false);
        return await inner.ListSchedulesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public ValueTask<int> MintDueAsync(IReadOnlyList<MintDecision> decisions, CancellationToken cancellationToken = default)
    {
        ThrowIfMaintenanceArmed("mint due");
        return inner.MintDueAsync(decisions, cancellationToken);
    }

    public ValueTask SetConcurrencyLimitAsync(string queue, int? limit, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.SetConcurrencyLimitAsync(queue, limit, actor, now, cancellationToken);

    public ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.GetJobAsync(jobId, cancellationToken);

    public ValueTask<IReadOnlyList<JobTransition>> GetJobHistoryAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.GetJobHistoryAsync(jobId, cancellationToken);

    public ValueTask<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
        => inner.ListJobsAsync(query, cancellationToken);

    public ValueTask<IReadOnlyList<QueueStateCount>> CountJobsAsync(CancellationToken cancellationToken = default)
    {
        _countEntered.TrySetResult();
        if (Parks("count jobs"))
        {
            return new(FaultOnCancellationAsync<IReadOnlyList<QueueStateCount>>(cancellationToken));
        }
        ThrowUnclassifiedWhileArmed(ref _countFaults, "count jobs");
        return inner.CountJobsAsync(cancellationToken);
    }

    public ValueTask<long> CountMatchingJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
        => inner.CountMatchingJobsAsync(query, cancellationToken);

    public ValueTask<IReadOnlyList<TagFacet>> FacetAsync(
        string key, JobQuery? baseQuery = null, int maxResults = int.MaxValue, CancellationToken cancellationToken = default)
        => inner.FacetAsync(key, baseQuery, maxResults, cancellationToken);

    public ValueTask<IReadOnlyList<TagSuggestion>> SuggestTagsAsync(TagSuggestQuery query, CancellationToken cancellationToken = default)
        => inner.SuggestTagsAsync(query, cancellationToken);

    public ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
        WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
        => inner.EnqueueWorkflowAsync(workflow, now, transaction, cancellationToken);

    public ValueTask<bool> MarkWorkflowCancelledAsync(Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => inner.MarkWorkflowCancelledAsync(workflowId, now, cancellationToken);

    public ValueTask<IReadOnlyList<WorkflowSnapshot>> ListWorkflowsAsync(CancellationToken cancellationToken = default)
        => inner.ListWorkflowsAsync(cancellationToken);

    public ValueTask<WorkflowGraph?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => HideWorkflows
            ? ValueTask.FromResult<WorkflowGraph?>(null)
            : inner.GetWorkflowAsync(workflowId, cancellationToken);

    public ValueTask<IReadOnlyList<QueueSettings>> ListQueueSettingsAsync(CancellationToken cancellationToken = default)
        => inner.ListQueueSettingsAsync(cancellationToken);

    public ValueTask<DependencyEdges> GetDependencyEdgesAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.GetDependencyEdgesAsync(jobId, cancellationToken);

    public ValueTask<int> PurgeTerminalAsync(
        TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs,
        CancellationToken cancellationToken = default)
    {
        ThrowIfMaintenanceArmed("purge terminal");
        _purgeCalls.AddOrUpdate(stateClass, 1, (_, calls) => calls + 1);
        if (TransientPurgeFaults == stateClass)
        {
            throw new TransientStoreException();
        }
        if (Parks("purge terminal"))
        {
            return new(FaultOnCancellationAsync<int>(cancellationToken));
        }
        return inner.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
    }

    public ValueTask<ObserverClaim> ClaimObserverDeliveriesAsync(
        ObserverClaimRequest request, CancellationToken cancellationToken = default)
        => Parks("observer claim")
            ? new(FaultOnCancellationAsync<ObserverClaim>(cancellationToken))
            : inner.ClaimObserverDeliveriesAsync(request, cancellationToken);

    public ValueTask ReportObserverDeliveriesAsync(
        ObserverDeliveryReport report, CancellationToken cancellationToken = default)
        => inner.ReportObserverDeliveriesAsync(report, cancellationToken);

    // Declared, not inherited. TryReportObserverDeliveriesAsync is a default interface member, so a
    // wrapper that leaves it out silently gets the default body - which calls the void twin and answers
    // Unreported, a value no store returns - and the fence verdict the inner store produced never
    // reaches the pump. Every new default member on IJobStore belongs here for the same reason.
    public ValueTask<ObserverReportOutcome> TryReportObserverDeliveriesAsync(
        ObserverDeliveryReport report, CancellationToken cancellationToken = default)
    {
        LastObserverReportBelief = report.BelievedLeaseExpiry;
        if (Interlocked.Decrement(ref _misattributeObserverReports) >= 0)
        {
            report = report with { WorkerId = "someone-else" };
        }
        return inner.TryReportObserverDeliveriesAsync(report, cancellationToken);
    }

    public ValueTask<long> GetObserverCursorAsync(string observerId, CancellationToken cancellationToken = default)
        => inner.GetObserverCursorAsync(observerId, cancellationToken);

    public ValueTask<ObserverLag> GetObserverLagAsync(ObserverLagRequest request, CancellationToken cancellationToken = default)
        => inner.GetObserverLagAsync(request, cancellationToken);

    public ValueTask<IReadOnlyList<ObserverDeadLetterRecord>> ListObserverDeadLettersAsync(
        string observerId, CancellationToken cancellationToken = default)
        => inner.ListObserverDeadLettersAsync(observerId, cancellationToken);

    public async ValueTask WritePumpStatusesAsync(
        IReadOnlyList<PumpStatus> statuses, DateTimeOffset reapBefore, int maxReap, CancellationToken cancellationToken = default)
    {
        _pumpStatusWrites.Enqueue(statuses);
        if (FailPumpStatusWrites)
        {
            throw new InvalidOperationException("forced Pump Status write fault");
        }
        if (HangNextPumpStatusWrite is { } ending)
        {
            HangNextPumpStatusWrite = null;
            await _hungPumpStatusWriteReleased.Task.ConfigureAwait(false);
            if (ending == HungWriteEnding.TimesOut)
            {
                throw new TimeoutException("forced connect timeout");
            }
            await inner.WritePumpStatusesAsync(statuses, reapBefore, maxReap, CancellationToken.None).ConfigureAwait(false);
            Interlocked.Increment(ref _landedPumpStatusWrites);
            _hungPumpStatusWriteLanded.TrySetResult();
            return;
        }
        if (PumpStatusWritesFaultOnCancellation)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new CancelledCommandException();
        }
        await inner.WritePumpStatusesAsync(statuses, reapBefore, maxReap, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _landedPumpStatusWrites);
    }

    public ValueTask<IReadOnlyList<PumpStatus>> ListPumpStatusesAsync(CancellationToken cancellationToken = default)
        => inner.ListPumpStatusesAsync(cancellationToken);

    public ValueTask<IReadOnlyList<PurgeWalkStatus>> ListPurgeWalksAsync(CancellationToken cancellationToken = default)
        => inner.ListPurgeWalksAsync(cancellationToken);
}
