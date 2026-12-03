using BackWave.Core;

namespace BackWave.Hosting;

/// <summary>
/// Configuration for a single worker group: which queues it serves, how it shares effort across them,
/// and how hard it runs. Each group registered with
/// <see cref="BackWaveBuilder.AddWorkerGroup(WorkerGroupOptions)"/> runs one or more background pumps —
/// its <see cref="Pumps"/> count.
/// </summary>
public sealed record WorkerGroupOptions
{
    /// <summary>
    /// The group's name. Must be unique within a single <c>AddBackWave</c> registration and appears in
    /// health, metrics, and logs to identify this group.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Which queues this group serves and how it shares effort across them — strict priority order or
    /// weighted fair-sharing.
    /// </summary>
    public required DispatchPolicy Policy { get; init; }

    /// <summary>
    /// The maximum number of jobs this group runs concurrently per node. Polling pauses while the pool
    /// is full and resumes as jobs finish. Defaults to 20.
    /// </summary>
    // A flat constant, deliberately NOT CPU-scaled (ADR 0036): the async pump has no
    // thread-per-job to starve, and a machine-independent admission bound protects the
    // low-connection identity. Consumers tune per-deployment via this knob.
    public int PoolSize { get; init; } = 20;

    /// <summary>
    /// How many independent pump loops this group runs in one process — its fetch-loop parallelism.
    /// Each pump is a self-contained claim → execute → report loop with its own <see cref="PoolSize"/>
    /// pool and its own claim stream, claiming under a distinct worker identity so the database hands
    /// each pump a disjoint set of jobs with no extra coordination. Defaults to <c>1</c>, which is
    /// exactly the single-loop behaviour; raising it is the lever for single-node throughput once one
    /// pump is bound by store round-trip latency rather than by concurrency or CPU. Must be at least 1.
    /// <para>
    /// Unlike <see cref="PoolSize"/>, whose idle slots cost nothing, each pump draws database
    /// connections whether busy or not — budget roughly <b>2–3 connections per pump</b> when sizing the
    /// client connection pool and the database's connection limit. A group with <c>Pumps = 4</c>, for
    /// example, draws on the order of 8–12 connections at steady state. Leave this at 1 unless a node is
    /// throughput-bound and has connection headroom to spare.
    /// </para>
    /// </summary>
    public int Pumps { get; init; } = 1;

    /// <summary>
    /// The maximum number of jobs claimed in a single poll. Defaults to 32. Two limits also apply. A group never
    /// claims more than <see cref="PoolSize"/>, because it never claims more than it can run. The store never
    /// returns more than its <see cref="BackWave.Storage.StoreBounds.MaxClaimBatch"/> ceiling, 256 by default.
    /// When the smaller of this value and <see cref="PoolSize"/> is above the store's ceiling, the group logs a
    /// warning when it starts and each claim returns at most the ceiling. To claim more, raise
    /// <c>Bounds.MaxClaimBatch</c> in the store options.
    /// </summary>
    public int MaxClaimBatch { get; init; } = 32;

    /// <summary>
    /// The maximum number of completed-job outcomes the group buffers before writing them to the store as
    /// one batched report, keeping the writer single-threaded so throughput rises without opening more
    /// database connections. A poll or heartbeat tick, or the group going idle, flushes any partial buffer
    /// first, so this never adds latency to a lone result. When <see langword="null"/>, defaults to
    /// <see cref="MaxClaimBatch"/>. A value below 1 writes each outcome on its own, as 1 does.
    /// </summary>
    public int? MaxOutcomeBatch { get; init; }

    /// <summary>
    /// How many jobs per pump whose handlers have returned may wait for their outcome to be written without
    /// holding a <see cref="PoolSize"/> slot. At 0, a job keeps its slot until that write completes, so a pump
    /// of short jobs spends much of its time waiting on writes. Above 0, up to this many jobs give their slots
    /// back as soon as their handlers return, and the pump claims and runs new jobs while the write is in
    /// flight. At most <see cref="PoolSize"/> handlers run at once either way.
    /// <para>
    /// The cost is what a crash or an outage runs again. A job whose outcome is not yet written runs again once
    /// its Lease lapses, so a pump can re-run up to <see cref="PoolSize"/> plus this value of jobs, against up
    /// to <see cref="PoolSize"/> at 0. While outcome writes fail, the pump stops using these extra slots until
    /// a write succeeds again. Above 0, a Wake-Up Hint that arrives during a claim can wait up to one
    /// <see cref="PollInterval"/> while slots are free.
    /// </para>
    /// <para>
    /// For short jobs that are safe to run twice, set this to <see cref="PoolSize"/>. Keep 0 for jobs that are
    /// costly or unsafe to run twice. A Concurrency Limit still holds, because a job keeps its Lease, and counts
    /// toward its Queue's Concurrency Limit, until its outcome is written. The <c>backwave.worker.outcomes.unwritten</c>
    /// metric counts the jobs that wait. Must not be negative. Defaults to 0.
    /// </para>
    /// </summary>
    public int UnwrittenOutcomeSlots { get; init; }

    // Batched, bounded polling is the sole correctness mechanism (ADR-0005); a wake-up hint only ever
    // brings a poll forward, never replaces it.
    /// <summary>
    /// How often the group polls for new work. A shorter interval lowers latency at the cost of more
    /// frequent store queries. Defaults to 1 second.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest the group waits between polls while it is idle. When set greater than
    /// <see cref="PollInterval"/>, an idle group backs off from <see cref="PollInterval"/> toward this
    /// ceiling - sleeping until the next scheduled job comes due, when the store reports it - instead of
    /// polling at the fixed rate, and returns to <see cref="PollInterval"/> the moment a poll claims work
    /// or finds work due now. A Wake-Up Hint triggers a poll but does not itself reset the floor. This
    /// lowers the store query load of an idle fleet.
    /// <para>
    /// Polling stays the sole correctness mechanism: the backoff is bounded by this ceiling, so
    /// the worst-case latency for newly enqueued work is at most this value even with no hint. On a store
    /// with a Wake-Up Hint channel an enqueue still wakes the group in milliseconds, so the ceiling only
    /// affects the rare lost-hint case. PostgreSQL hints across processes with no configuration. Oracle
    /// hints across processes once <c>EnableWakeUpHints</c> is on. SQLite hints only the pumps in its own
    /// process, so a pump in another process waits out the ceiling. On a polling-only store (SQL Server)
    /// the ceiling is the direct latency ceiling for newly enqueued work.
    /// </para>
    /// <para>
    /// Defaults to <see cref="TimeSpan.Zero"/>, which disables idle backoff: the group polls at the fixed
    /// <see cref="PollInterval"/>, exactly as before. Any value at or below <see cref="PollInterval"/> is
    /// treated the same way.
    /// </para>
    /// </summary>
    public TimeSpan MaxPollInterval { get; init; }

    /// <summary>
    /// How often background maintenance runs — expiring lapsed leases, loading and minting recurring
    /// schedules, and purging retained history — separately from claim polling. Set it slower than
    /// <see cref="PollInterval"/> so claim polls stay a cheap fast path. A missed sweep only delays
    /// maintenance by this much; it never affects correctness. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan MaintenanceInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a claimed job's lease is held before it lapses. If the worker crashes or stalls, the
    /// job becomes claimable by another node after this window. The group heartbeats to renew the
    /// lease while a job runs. Defaults to 60 seconds.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How often the group renews the leases of its in-flight jobs. When <see langword="null"/>,
    /// defaults to one third of <see cref="LeaseDuration"/>, so a lease survives a couple of missed
    /// heartbeats before lapsing.
    /// </summary>
    public TimeSpan? HeartbeatInterval { get; init; }

    /// <summary>
    /// How long EACH PUMP of the group may spend giving work back when it stops cleanly. On shutdown a
    /// pump first waits out the jobs it still has running, then reports the outcomes those jobs left
    /// buffered, then relinquishes the leases it still holds so those jobs return to the queue at once
    /// instead of waiting out <see cref="LeaseDuration"/> on a node that is gone. All three steps share
    /// this one budget, in that order, and the relinquish keeps a reserved fifth of it that no earlier
    /// step can spend.
    /// <para>
    /// The budget is per pump, not per group and not per host: a group runs <see cref="Pumps"/> of
    /// them, and a host runs every group. It is clamped at four fifths of the host's own
    /// <see cref="Microsoft.Extensions.Hosting.HostOptions.ShutdownTimeout"/>, which bounds one pump -
    /// the host stops its hosted services one at a time unless
    /// <see cref="Microsoft.Extensions.Hosting.HostOptions.ServicesStopConcurrently"/> is set, so those
    /// per-pump budgets are additive against a window they share. What bounds their SUM is the host's
    /// own stop token: every hand-back is linked to it, so the host's deadline cuts a hand-back short
    /// rather than leaving it writing to the store after the host stopped waiting. Size this option
    /// against the host's window and the number of pumps that must stop inside it.
    /// </para>
    /// Whatever the budget does not cover simply lapses as it does today, which costs latency and
    /// nothing else. Defaults to 5 seconds; set it to <see cref="TimeSpan.Zero"/> to skip the hand-back
    /// entirely.
    /// </summary>
    public TimeSpan ShutdownBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What a pump does when a store call fails with a fault that is not recognized as transient - for
    /// example a provider error a database failover raises that neither the provider nor the store adapter
    /// marks as transient. Defaults to <see cref="UnclassifiedStoreFaultAction.Halt"/>: the pump
    /// fail-stops and stays stopped until the process restarts.
    /// <para>
    /// Set it to <see cref="UnclassifiedStoreFaultAction.Degrade"/> to have the pump keep running and retry
    /// on the next poll instead, as it does for a transient fault. Any exception raised inside a store call
    /// degrades, an adapter's own argument check included. A named invariant violation, a fault in the
    /// pump's own code, and any fault that does not come from a store call still fail-stop the pump, and so
    /// does a Job Output or Job Tag rejection that the pump cannot match to its batch. The
    /// tradeoff: a store defect that fails every call no longer stops the pump, so it shows only as a
    /// degraded health state and a Warning log on every poll. See <see cref="UnclassifiedStoreFaultAction.Degrade"/>
    /// for what lapsed leases and the degraded mark mean while faults continue.
    /// </para>
    /// </summary>
    public UnclassifiedStoreFaultAction UnclassifiedStoreFaults { get; init; } = UnclassifiedStoreFaultAction.Halt;

    /// <summary>
    /// How failed jobs are retried: the backoff schedule and the attempt ceiling after which a job is
    /// dead-lettered. Defaults to the standard retry policy.
    /// </summary>
    public RetryPolicy RetryPolicy { get; init; } = RetryPolicy.Default;

    /// <summary>
    /// How terminal jobs are kept and then purged from the store. On by default; set to
    /// <see langword="null"/> to disable retention sweeping entirely.
    /// </summary>
    public RetentionPolicy? Retention { get; init; } = RetentionPolicy.Default;
}
