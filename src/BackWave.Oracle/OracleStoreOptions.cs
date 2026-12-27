using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Oracle;

/// <summary>
/// Configuration for the Oracle storage adapter. Supply at minimum a <see cref="ConnectionString"/>;
/// the remaining settings have safe production defaults.
/// </summary>
public sealed record OracleStoreOptions
{
    /// <summary>
    /// The ODP.NET connection string the adapter uses for every database operation. Required. Point it
    /// at the database that holds (or will hold) the BackWave schema. The store opens every connection from
    /// this string unchanged, so an app that uses the same string shares one ODP.NET pool with the store, and
    /// the pool settings in it, such as <c>Max Pool Size</c>, cap the sessions of both together. The store
    /// compares and sorts text in binary whatever <c>NLS_COMP</c> and <c>NLS_SORT</c> a session has, apart from
    /// the prefix match of a tag suggestion under <c>NLS_COMP = LINGUISTIC</c>, and it never changes a session's
    /// NLS settings or isolation level. A pooled session keeps an isolation level that your app set with
    /// <c>ALTER SESSION SET ISOLATION_LEVEL</c>, and the store's transactions on that session then run at that
    /// level. Reset it to <c>READ COMMITTED</c> before you close such a connection, or give the store a string
    /// of its own, which gets a pool of its own. A transactional enqueue runs on your connection, at that
    /// session's isolation level. Inside an ambient <see cref="System.Transactions.TransactionScope"/>, unless
    /// this string sets <c>Enlist</c> to <c>false</c> or <c>dynamic</c>, the store's connection joins the
    /// transaction and, when your app uses the same string, shares your app's session in the scope. In the
    /// scope, a store call throws <see cref="NotSupportedException"/> (ORA-50130) while your app holds a
    /// connection open, and a call that begins a transaction of its own, such as an enqueue, throws
    /// <see cref="InvalidOperationException"/> (ORA-50006). Make those calls after you close your connection,
    /// outside the scope, or inside a <c>TransactionScope</c> created with
    /// <see cref="System.Transactions.TransactionScopeOption.Suppress"/>.
    /// </summary>
    public required string ConnectionString { get; init; }

    /// <summary>
    /// When <see langword="true"/>, the adapter applies its versioned schema scripts the first time it
    /// touches the database. When <see langword="false"/> (the default), it assumes the schema is
    /// already in place and refuses to run against a missing one. Leave it off in production and apply
    /// the schema as part of your deployment pipeline; turn it on for tests and local development where
    /// creating the schema on demand is convenient. Either way, a schema-version mismatch stops the
    /// workers before any job state can be corrupted.
    /// </summary>
    public bool AutoMigrate { get; init; }

    /// <summary>
    /// When <see langword="true"/> (the default), a cold-booting fleet survives the transient connection
    /// faults of a first-boot handshake storm: the migration retries with a bounded backoff instead of
    /// crashing startup. On Oracle the schema script is idempotent and concurrency-safe on its own - every
    /// object is created through a guarded block that swallows the duplicate-object and duplicate-key
    /// races, and Oracle serializes DDL on each object inside the database - so several nodes can apply it
    /// at once without a database lock. Setting this to <see langword="false"/> runs the script once with
    /// no transient retry; it is safe when the deployment already serializes migration itself (a single
    /// migration job, or one node booting before the rest). Either way the migration never lowers the
    /// deployed version. Applies only when <see cref="AutoMigrate"/> is on; has no effect otherwise.
    /// </summary>
    public bool CoordinateMigration { get; init; } = true;

    /// <summary>
    /// The Oracle schema (the owning user) that holds every BackWave table, index, and sequence. Defaults
    /// to <c>backwave</c>. Change it to place the job store under a schema that fits your naming
    /// conventions or to keep it clear of other applications' objects in a shared database. The same name
    /// must be used everywhere the store touches this database - auto-migrate, out-of-band migration, and
    /// every query all read it from here - so set it once and leave it fixed for the life of the data.
    /// Must be a valid unqualified identifier: 1-128 characters, a letter or underscore followed by
    /// letters, digits, or underscores; any other value is rejected when the store is created.
    /// </summary>
    public string SchemaName { get; init; } = "backwave";

    /// <summary>
    /// The size and batch limits the store enforces - maximum payload size, claim batch size, and the
    /// like. Defaults to <see cref="StoreBounds.Default"/>. Tighten or loosen these to match your
    /// database's capacity and your jobs' payload sizes. Three bounds have a ceiling set by their columns. The
    /// job_tags key and value columns are VARCHAR2(256 CHAR), so <see cref="StoreBounds.MaxTagKeyLength"/> and
    /// <see cref="StoreBounds.MaxTagValueLength"/> can only be tightened here, and a value above 256 is
    /// rejected when the store is created. The Agents governance text columns are VARCHAR2(1000 CHAR), so a
    /// <see cref="StoreBounds.MaxGovernanceTextLength"/> above 1000 is rejected when the store is created.
    /// </summary>
    public StoreBounds Bounds { get; init; } = StoreBounds.Default;

    /// <summary>
    /// How much per-job history the store records: nothing, state transitions only, or transitions plus
    /// captured failure detail. Defaults to recording transitions and failure detail, so the dashboard
    /// timeline and error messages work out of the box. Changing this affects only what new transitions
    /// write - it is a configuration change, never a schema change. Lower it to reduce write volume when
    /// you do not need the history.
    /// </summary>
    public JobHistoryPolicy HistoryPolicy { get; init; } = JobHistoryPolicy.TransitionsAndFailureDetail;

    /// <summary>
    /// When <see langword="true"/>, the adapter wakes an idle worker the moment a due job is enqueued,
    /// through Oracle <c>DBMS_ALERT</c>, instead of waiting out the poll interval. Off by default. This is
    /// a latency optimization only - polling stays the sole correctness mechanism, so a job is always
    /// picked up on the next poll even with the hint off or its channel down (see the Wake-Up Hint
    /// contract). Three costs come with turning it on:
    /// <list type="bullet">
    /// <item>The connecting user needs an <c>EXECUTE</c> grant on <c>SYS.DBMS_ALERT</c>.</item>
    /// <item>Each pump holds one extra dedicated database session that waits for signals, so a worker group
    /// with <c>Pumps = N</c> parks N of them.</item>
    /// <item><c>DBMS_ALERT.SIGNAL</c> holds a lock on the alert until the enclosing transaction commits, so
    /// concurrent hinted enqueues in the same schema serialize on it; under a long-lived Transactional
    /// Enqueue that hold lasts the caller's whole transaction.</item>
    /// </list>
    /// If the grant is missing or the channel fails, the adapter keeps polling. When a
    /// <see cref="LoggerFactory"/> is supplied, it also logs one warning for that outage.
    /// Some managed Oracle offerings (for example Autonomous Database) restrict <c>DBMS_ALERT</c>; leave
    /// this off there.
    /// </summary>
    public bool EnableWakeUpHints { get; init; }

    /// <summary>
    /// Optional logger factory. When supplied, the adapter records a schema-migration event at Information
    /// level after applying the schema on first use (when <see cref="AutoMigrate"/> is on), and logs one
    /// warning if the wake-up hint channel is unavailable (see <see cref="EnableWakeUpHints"/>). Null (the
    /// default) disables both logs with no allocation.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// A test-only hook for fault-injection; leave <see langword="null"/> (the default) in
    /// production. When set, the adapter invokes it at a named point partway through a multi-step
    /// operation, inside the open transaction and before commit. Throwing from the hook aborts that
    /// transaction, which must roll back every effect - letting a test prove the store's writes are
    /// all-or-nothing. The argument is the named point reached (for example <c>"claim"</c> or
    /// <c>"enqueue"</c>).
    /// </summary>
    // Internal: this is a test-affordance for the conformance/unit suites, not a
    // consumer API; granted to the test assemblies via [InternalsVisibleTo].
    internal Func<string, CancellationToken, Task>? FaultHook { get; init; }
}
