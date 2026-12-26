using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.SqlServer;

/// <summary>
/// The SQL Server-backed job store. Construct one with a connection string and register it as your
/// BackWave storage; it persists every job, schedule, and workflow in SQL Server. Claim contention
/// is resolved inside the database, so many worker processes can share one database safely, and each
/// multi-step state change runs in a single transaction, so a crash partway through never leaves a
/// half-applied result. The database schema must already exist — apply it as part of your deployment,
/// or set the options to create it on first use.
/// </summary>
/// <remarks>
/// <para>
/// A write in your transaction that throws, or that returns a result that writes nothing, leaves none of its rows in
/// your transaction, so you can still commit your own writes. A write of more than one statement takes a savepoint
/// first and rolls back to it. The one exception is the run's inbox row, which a write that names a run takes before
/// its savepoint: a signal post, deny, or expiry, a control hold, a run continuation, and a budget set for a run. Keep
/// XACT_ABORT OFF, the SqlClient default. Under XACT_ABORT ON, an error inside the write ends your whole transaction,
/// also a duplicate key that the write reports as a result: a workflow enqueue that loses a race for a member's job id
/// returns <see cref="WorkflowEnqueueResult.DuplicateMember"/>, and your commit then throws
/// <see cref="InvalidOperationException"/>. A transaction that cannot take a savepoint, such as one that accessed a
/// memory-optimized table, fails such a write with <see cref="SqlException"/> 12326.
/// </para>
/// <para>
/// Each of those writes locks the run's inbox row first and holds it until you commit. Use a READ COMMITTED,
/// REPEATABLE READ, or SERIALIZABLE transaction. In a SERIALIZABLE transaction SQL Server also holds a lock on each key
/// range that a read in it covers until you commit, so two SERIALIZABLE transactions that each make several writes can
/// deadlock, and SQL Server then rolls one of them back with <see cref="SqlException"/> 1205, which you can retry. In a
/// SNAPSHOT transaction, a write fails with
/// <see cref="SqlException"/> 3960, which rolls back your whole transaction, when a row it must change or lock was
/// changed or inserted by another transaction after your snapshot began; the write then stores nothing. Such rows
/// include the run's inbox row for each of those writes, the one control epoch row for an apply or a lift of an agent
/// control, the budget rows of a reserve, a close, or a budget set, the reservation row of a close, and the approval
/// and audit run attribute rows of a governance decision or record.
/// </para>
/// <para>
/// An append to a workflow, a control hold of an agent slot, and a run continuation in your transaction read the
/// workflow's cancel mark with a shared lock that they hold until you commit. A locking read sees the latest committed
/// row, so a workflow cancel that committed before the read refuses the write at every isolation level, also in a
/// SNAPSHOT transaction whose snapshot began before the cancel.
/// </para>
/// <para>
/// A pooled connection keeps the last isolation level set on it, for example by a SERIALIZABLE transaction that your
/// app ran on the same connection string. With no ambient System.Transactions transaction, a statement of a store
/// operation that runs outside a transaction, other than the schema check and migration statements described below,
/// runs at READ COMMITTED whatever level the connection kept, and a transaction that the store begins runs at READ
/// COMMITTED, the level that SqlClient uses for a transaction begun with no level, so the connection goes back to the
/// pool at READ COMMITTED. In your transaction, the store runs at your isolation level and does not change it. While
/// an ambient System.Transactions transaction flows into a store call, as it does from a TransactionScope created
/// with <see cref="System.Transactions.TransactionScopeAsyncFlowOption.Enabled"/>, the store does not set READ
/// COMMITTED on a statement that it runs outside a transaction. That statement runs at the level that its connection
/// has: the level that the ambient transaction gives a connection that enlists in it, as a connection does by
/// default, or, with <c>Enlist=false</c> in the connection string, the level that the pooled connection kept. Where
/// that level is SERIALIZABLE, such a statement that skips locked rows, as in
/// <see cref="ClaimDirtyRunSummariesAsync"/>, <see cref="WritePumpStatusesAsync"/>, and
/// <see cref="PurgeTerminalAsync"/>, fails with <see cref="SqlException"/> 650. The first store call that reaches the
/// database also checks the schema version and, with <see cref="SqlServerStoreOptions.AutoMigrate"/> on, migrates the
/// schema first. The version check and the migration statements set no isolation level. With no ambient
/// System.Transactions transaction, the version check and each migration statement outside the coordinated
/// migration's transaction, which is every statement when <see cref="SqlServerStoreOptions.CoordinateMigration"/> is
/// off, run at the level that the connection kept.
/// </para>
/// <para>
/// This store sends no wake-up hint. A signal post that wakes a waiting agent slot makes the slot's successor due
/// at once, and a worker claims it at its next poll, so the wait after the post is at most the worker's poll
/// interval.
/// </para>
/// </remarks>
/// <param name="options">
/// Connection string and behavior settings for the store. The connection string is required; the
/// remaining settings default to safe production values.
/// </param>
/// <exception cref="ArgumentException">
/// <see cref="SqlServerStoreOptions.SchemaName"/> is not a valid SQL Server schema name (1 to 128 characters: a letter
/// or underscore, then letters, digits, or underscores); or <see cref="StoreBounds.MaxTagKeyLength"/> or
/// <see cref="StoreBounds.MaxTagValueLength"/> in <see cref="SqlServerStoreOptions.Bounds"/> is more than 200, the
/// width of the tag key and value columns; or <see cref="StoreBounds.MaxGovernanceTextLength"/> is more than 450,
/// the width of the governance audit text columns. On SQL Server these bounds can only be tightened.
/// </exception>
/// <example>
/// <code>
/// services.AddBackWave(backwave =&gt;
/// {
///     backwave.UseStore(new SqlServerJobStore(new SqlServerStoreOptions
///     {
///         ConnectionString = connectionString,
///     }));
/// });
/// </code>
/// </example>
public sealed partial class SqlServerJobStore(SqlServerStoreOptions options) : IJobStore, IStoreFaultClassifier
{
    // The EFFECTIVE Job History Policy (§5.12, ADR 0011): the configured rung with the top one
    // downgraded by the Failure Detail env kill-switch. Resolved once — env is an input to the run.
    private readonly JobHistoryPolicy _historyPolicy = JobHistoryPolicyResolver.Resolve(options.HistoryPolicy);

    // Swaps the canonical 'backwave' schema qualifier for the configured SchemaName in every query
    // and DDL script (ADR 0040). The default schema is a zero-cost passthrough.
    private readonly SchemaRewriter _schema = new(options.SchemaName);
    private readonly SemaphoreSlim _readyGate = new(1, 1);
    private bool _ready;

    // The one place a SQL Server command is built, so the configured schema is swapped into every
    // query (ADR 0040). Positional (sql, connection[, transaction]) mirrors SqlCommand's own
    // constructor, so command construction reads unchanged at every call site.
    private SqlCommand Cmd(string sql, SqlConnection connection, SqlTransaction? transaction = null)
        => new(_schema.Rewrite(sql), connection, transaction);

    // Tags-in-use signal (issue 0169). Under the no-tags configuration the job_tags table is empty,
    // so a claim must not pay an unconditional tag-hydration round-trip. Once any Tag is seen — or
    // written on THIS process — the signal latches true and every later claim hydrates; while false,
    // a single cheap EXISTS probe runs at most once per TagsProbeRefreshMs, amortized across every
    // claim in the window (never per claim). A stale true merely restores the old unconditional
    // round-trip, so the latch never has to be cleared.
    // One logger for the whole store, resolved once from the configured factory (a no-op logger when
    // none is supplied). The invariant-degrade sites need it: the metric counts every trigger, but the
    // message that names the observer, the real lease owner and the two timestamps only reaches an
    // operator through the log.
    private readonly ILogger _logger =
        options.LoggerFactory?.CreateLogger(SqlServerDiagnostics.SourceName) ?? NullLogger.Instance;

    private const long TagsProbeRefreshMs = 5_000;
    private volatile bool _tagsInUse;
    private long _tagsProbeTicks;

    // Per-Queue unlimited-Queue cache (issue 0170). The Concurrency Limit (I3) and Paused flag (§5.8)
    // share one queue_limits row, mutated only by rare operator actions; a claim on a limited or paused
    // Queue must lock and read that row, but the common unlimited, unpaused Queue need not pay the
    // round-trip + UPDLOCK at all. A claim that observes a Queue unlimited AND unpaused stamps it here
    // with the config generation seen BEFORE the read and the wall-clock tick; a later claim skips the
    // round-trip while that stamp's generation is still current AND it is younger than QueueLimitRefreshMs.
    // The generation fence closes a race the row lock cannot: UPDLOCK on a not-yet-existent queue_limits
    // row locks nothing, so it does not serialize against the FIRST pause/limit insert — an in-flight
    // claim could otherwise publish a pre-change "unlimited" stamp after that write committed.
    // STALENESS BOUND: a pause/limit set on ANOTHER process is honored within QueueLimitRefreshMs; one set
    // on THIS process bumps the generation (InvalidateQueueConfig), immediately staling every stamp — even
    // one written afterward by a claim that read the old state — so the next claim re-reads under lock.
    // Keys come only from the claim's polled-Queue set (request.Queues), so the map is bounded by the
    // node's configuration, not by the (unbounded) space of Queue names jobs may target.
    private const long QueueLimitRefreshMs = 5_000;
    private long _queueConfigGeneration;
    private readonly ConcurrentDictionary<string, QueueConfigStamp> _unlimitedQueues = new();

    // One immutable stamp per cached Queue, read as a single atomic reference (never a torn multi-field
    // struct read): the config generation observed before the read, and the tick the stamp was taken.
    private sealed record QueueConfigStamp(long Generation, long Ticks);

    /// <inheritdoc/>
    public bool SupportsTransactionalEnqueue => true;

    /// <inheritdoc/>
    public JobHistoryPolicy HistoryPolicy => _historyPolicy;

    /// <inheritdoc/>
    public StoreBounds Bounds { get; } = RejectGovernanceTextWiderThanColumn(RejectTagBoundsWiderThanColumn(options.Bounds));

    // The job_tags key/value columns are nvarchar(200) and the schema is BackWave's to version, so on
    // this adapter the tag bounds can only be tightened. A wider bound would pass the enqueue guard
    // and the sized bind would clip the tag client-side, which is the truncation the bound exists to
    // prevent - so reject it when the store is created.
    private const int TagColumnLength = 200;

    private static StoreBounds RejectTagBoundsWiderThanColumn(StoreBounds bounds)
    {
        if (bounds.MaxTagKeyLength > TagColumnLength || bounds.MaxTagValueLength > TagColumnLength)
        {
            throw new ArgumentException(
                $"MaxTagKeyLength and MaxTagValueLength cannot exceed {TagColumnLength} on SQL Server: the job_tags " +
                $"key and value columns are nvarchar({TagColumnLength}). These bounds can only be tightened on this adapter.",
                nameof(options));
        }
        return bounds;
    }

    // A sized bind would clip a record's capability, a control's scope, a hold's scope, or an exporter id longer than
    // this, so a wider bound is rejected when the store is created, as the tag bounds are.
    private const int GovernanceTextColumnLength = 450;

    private static StoreBounds RejectGovernanceTextWiderThanColumn(StoreBounds bounds)
    {
        if (bounds.MaxGovernanceTextLength > GovernanceTextColumnLength)
        {
            throw new ArgumentException(
                $"MaxGovernanceTextLength cannot exceed {GovernanceTextColumnLength} on SQL Server: the governance audit " +
                $"columns it bounds are nvarchar({GovernanceTextColumnLength}). This bound can only be tightened on this adapter.",
                nameof(options));
        }
        return bounds;
    }

    /// <summary>Migrate (if opted in) and verify the schema version exactly once.</summary>
    private async ValueTask EnsureReadyAsync(CancellationToken cancellationToken)
    {
        if (_ready)
        {
            return;
        }
        await _readyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ready)
            {
                return;
            }
            if (options.AutoMigrate)
            {
                await SqlServerMigrator.MigrateAsync(options.ConnectionString, options.SchemaName, options.CoordinateMigration, cancellationToken).ConfigureAwait(false);
                BackWaveLog.MigrationApplied(_logger, "mssql");
            }
            await SqlServerMigrator.VerifySchemaVersionAsync(options.ConnectionString, options.SchemaName, _logger, cancellationToken).ConfigureAwait(false);
            _ready = true;
        }
        finally
        {
            _readyGate.Release();
        }
    }

    private async ValueTask<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    // A SqlTransaction that committed or rolled back has no connection.
    private static (SqlConnection Connection, SqlTransaction Transaction) Enlist(DbTransaction transaction)
        => transaction is SqlTransaction { Connection: { } connection } sqlTransaction
            ? (connection, sqlTransaction)
            : throw new ArgumentException("The SQL Server adapter enlists in SqlTransaction instances only.", nameof(transaction));

    private async ValueTask<T> InWriteTransactionAsync<T>(
        DbTransaction? transaction, string savepoint,
        Func<SqlConnection, SqlTransaction, ValueTask<(T Result, bool Keep)>> write, CancellationToken cancellationToken,
        Func<SqlConnection, SqlTransaction, ValueTask>? lockFirst = null)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            return await InSavepointAsync(transaction, savepoint, write, lockFirst).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (lockFirst is not null)
        {
            await lockFirst(connection, ownTransaction).ConfigureAwait(false);
        }
        var (result, keep) = await write(connection, ownTransaction).ConfigureAwait(false);
        if (keep)
        {
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ownTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // With XACT_ABORT off, SQL Server rolls back only the statement that failed, so a caller that catches the error
    // and commits would commit the statements before it. A deadlock victim or a killed session has lost the whole
    // transaction, so the rollback to the savepoint fails as well. A rollback to a savepoint releases the locks taken
    // after it, so lockFirst runs before the savepoint and the caller holds its locks to the commit. The savepoint
    // name is at most 32 characters.
    private static async ValueTask<T> InSavepointAsync<T>(
        DbTransaction transaction, string savepoint,
        Func<SqlConnection, SqlTransaction, ValueTask<(T Result, bool Keep)>> write,
        Func<SqlConnection, SqlTransaction, ValueTask>? lockFirst = null)
    {
        var (connection, callerTransaction) = Enlist(transaction);
        if (lockFirst is not null)
        {
            await lockFirst(connection, callerTransaction).ConfigureAwait(false);
        }
        callerTransaction.Save(savepoint);
        (T Result, bool Keep) written;
        try
        {
            written = await write(connection, callerTransaction).ConfigureAwait(false);
        }
        catch
        {
            RollBackIgnoringItsOwnFault(callerTransaction, savepoint);
            throw;
        }
        // Under XACT_ABORT ON, an error the write caught has already ended the caller's transaction.
        if (!written.Keep && callerTransaction.Connection is not null)
        {
            callerTransaction.Rollback(savepoint);
        }
        return written.Result;
    }

    private static void RollBackIgnoringItsOwnFault(SqlTransaction transaction, string savepoint)
    {
        try
        {
            transaction.Rollback(savepoint);
        }
        catch (Exception)
        {
        }
    }

    // Test-only failpoint (issue 0034): a no-op in production (hook null), but a test arms
    // SqlServerStoreOptions.FaultHook to throw at a named point between the effects of a
    // multi-effect operation, proving the surrounding transaction makes them all-or-nothing.
    private Task FailpointAsync(string name, CancellationToken cancellationToken)
        => options.FaultHook?.Invoke(name, cancellationToken) ?? Task.CompletedTask;

    // The effective jobs-table name for the db.collection.name span attribute, honoring a custom
    // SchemaName through the same rewrite choke point every query goes through (identity by default).
    private string JobsCollection => _schema.Rewrite("backwave.jobs");

    // Classifies a store fault for the backwave.store.faults metric tag, mirroring the host's own
    // transient/terminal split: DbException.IsTransient, a bare TimeoutException, and this adapter's
    // IsTransientFault, which classifies the SQL Server faults that SqlClient leaves IsTransient false on.
    // This is emit-only - the host still makes the real retry/fail-stop decision from the rethrown exception.
    private bool IsTransientStoreFault(Exception exception)
        => exception is DbException { IsTransient: true } or TimeoutException || IsTransientFault(exception);

    // Bounded deadlock retry for the hot-path writes. SQL Server picks one victim of a deadlock and
    // rolls its transaction back whole, so a losing attempt leaves no effect behind and the operation
    // can run again from the start. What is wrapped here is always exactly ONE transaction, fenced on
    // the state it writes, so a replay either does the same work or reports a stale lease, which is the
    // right answer once another node took the job over. ReportOutcome, ReportOutcomes, ExpireLeases and
    // RelinquishLeases each open their own connection for that one transaction; Claim commits once per
    // Queue, so its unit is ClaimQueueAsync - a single Queue's transaction on a connection the claim
    // keeps open across the Queues - and NOT the whole claim, which would re-run the Queues that already
    // committed and strand their jobs Leased until the lease expired. Nothing wraps a claim as a whole,
    // and nothing needs to: the only work outside the per-Queue loop is the one-time schema check, the
    // Tag-presence probe, the Tag hydration and the next-due read, and every one of those is a hint-free
    // read issued with no transaction open. The schema turns RCSI on, so those reads are served from row
    // versions instead of taking shared locks, which leaves them nothing to be deadlocked over.
    // Enqueue is not wrapped: it can join a caller's transaction, and a deadlock dooms that transaction
    // too, so only the caller can start it over.
    // This covers the residual risk, not the cause. A deadlock here comes from a lock footprint wider
    // than the batch, and the statements that make the footprint are shaped to seek their own rows in
    // §5.2, §5.5 and §5.6. What no shape controls is the plan the optimizer picks for a foreign-key
    // check, so a rare loss can still occur, and the fleet pays milliseconds for it instead of failing
    // a maintenance sweep. On exhaustion the last fault propagates, and IsTransientFault tells the host to
    // retry it on the next poll instead of fail-stopping the group.
    private const int DeadlockVictim = 1205;

    /// <summary>
    /// Tells the host whether a fault this store raised is transient. On a transient fault the Worker Group
    /// degrades and its pump retries the call later. Any other fault is unclassified, and by default the group
    /// halts on it (<c>WorkerGroupOptions.UnclassifiedStoreFaults</c> can make the group degrade instead). SqlClient
    /// leaves <c>DbException.IsTransient</c> false on every <see cref="SqlException"/>, so this store classifies SQL
    /// Server faults itself.
    /// </summary>
    /// <param name="exception">The exception that a call to this store threw.</param>
    /// <returns>
    /// <c>true</c> when <paramref name="exception"/> is a <see cref="SqlException"/> for a transient SQL Server
    /// fault. <c>false</c> for every other exception, which the host then treats as unclassified unless its own
    /// rules read it as transient (<c>DbException.IsTransient</c> set, or a <see cref="TimeoutException"/>).
    /// </returns>
    /// <remarks>
    /// <para>
    /// Transient: a connection that breaks, is killed, or is reset while the store uses it, also a session killed
    /// while its statement runs (error 596); a connect that is refused, times out, or cannot find the host, as in a
    /// network drop or a failover; a command timeout (-2); a deadlock victim (1205) and the lock errors 1204 and
    /// 1222; and the errors that SQL Server and Azure SQL return while a database fails over, starts, is busy, or
    /// is out of resources, such as 4060, 40197, 40501, 40613, 10928 and 10929.
    /// </para>
    /// <para>
    /// Not transient: a TLS failure (an untrusted certificate, a host name mismatch, an encryption mismatch), a
    /// failed login (18456), a constraint violation (such as 2627, 2601, 547 or 515), a syntax or programming error,
    /// and an error that the server itself sends at a fatal severity, such as a <c>RAISERROR</c> at severity 20, a
    /// corruption error, or a version error.
    /// </para>
    /// <para>
    /// A mistyped database name (4060), a login with no access to the database (also 4060), and a mistyped host
    /// name, port, or instance name also read as transient, because SQL Server and SqlClient report them the same way as a
    /// database or host that is failing over. So do a Data Source that SqlClient cannot parse, a few faults that
    /// SqlClient raises while it opens a connection, such as a prelogin or routing error, and a statement that the
    /// server ends with "A severe error occurred on the current command" and no other error, because SqlClient
    /// reports them the same way as a broken connection. On Windows, a TLS protocol mismatch can come back as a
    /// connection reset and read as transient too, and a statement that always runs past its command timeout (-2)
    /// keeps failing as transient. Such a fault leaves the group degraded and retrying instead of halted. The group's
    /// degraded health entry names the fault.
    /// </para>
    /// <para>
    /// A connection that SqlClient finds broken while it reads or writes asynchronously can, rarely, reach the host
    /// as an <see cref="InvalidOperationException"/> ("Invalid operation. The connection is closed.") from the
    /// store's own transaction instead of the <see cref="SqlException"/>. That fault is not classified here, so by
    /// default the group halts on it. Set <c>WorkerGroupOptions.UnclassifiedStoreFaults</c> to <c>Degrade</c> to
    /// retry it as well.
    /// </para>
    /// </remarks>
    public bool IsTransientFault(Exception exception)
        => exception is SqlException fault && SqlServerFaultCodes.IsTransient(fault);

    private static async ValueTask<T> RetryOnDeadlockAsync<T>(
        Func<ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (SqlException exception) when (attempt < maxAttempts && exception.Number == DeadlockVictim)
            {
                // Count the loss that the caller never sees. The activity is null on purpose, because
                // an attempt that goes on to succeed must not leave an error status on its span.
                SqlServerDiagnostics.RecordStoreFault(activity: null, exception, isTransient: true);
                await Task.Delay(TimeSpan.FromMilliseconds(5 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // ── §5.1 Enqueue ────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<EnqueueResult> EnqueueAsync(
        NewJob job, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("enqueue", JobsCollection);
        try
        {
            return await EnqueueUntracedAsync(job, now, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<EnqueueResult> EnqueueUntracedAsync(
        NewJob job, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The parent set is a set (§5.1): duplicate ids collapse before any rule applies.
        job = job.WithDistinctParents();

        if (BoundsRejection(job) is { } rejected)
        {
            return rejected;
        }

        return await InWriteTransactionAsync(
                transaction, "enqueue_write",
                async (connection, writing) =>
                    (await EnqueueCoreAsync(connection, writing, job, now, cancellationToken).ConfigureAwait(false), true),
                cancellationToken)
            .ConfigureAwait(false);
    }

    // A tag is rejected here, ahead of the sized nvarchar bind in InsertTagsAsync, which would otherwise clip an
    // over-long tag to the column width without an error.
    private EnqueueResult? BoundsRejection(NewJob job)
    {
        if (job.Payload.Length > options.Bounds.MaxPayloadBytes)
        {
            return EnqueueResult.PayloadTooLarge;
        }
        if (job.WireName.Length > options.Bounds.MaxWireNameLength)
        {
            return EnqueueResult.WireNameTooLong;
        }
        if (options.Bounds.FindOverLengthTag(job.Tags) is not null)
        {
            return EnqueueResult.TagTooLong;
        }
        if (job.Parents.Count > options.Bounds.MaxParentsPerJob)
        {
            return EnqueueResult.TooManyParents;
        }
        return null;
    }

    private async ValueTask<EnqueueResult> EnqueueCoreAsync(
        SqlConnection connection, SqlTransaction transaction, NewJob job, DateTimeOffset now,
        CancellationToken cancellationToken, Guid? workflowId = null)
    {
        // Lock the parents (if any) so a concurrent terminal transition cannot race the
        // latch we are about to record (invariant I2).
        var pendingParents = new List<Guid>();
        var cancelledByParent = (JobState?)null;
        if (job.Parents.Count > 0)
        {
            // Lock the parent rows one at a time in a single deterministic id order — the same
            // order latch resolution locks child sets — so an enqueue and a concurrent terminal
            // outcome over overlapping rows can never deadlock (sorted-id lock ordering, issue 0032).
            var states = new Dictionary<Guid, JobState>();
            var sortedParents = job.Parents.ToArray();
            Array.Sort(sortedParents);
            foreach (var parentId in sortedParents)
            {
                await using var parent = Cmd(
                    "SELECT state FROM backwave.jobs WITH (UPDLOCK, ROWLOCK) WHERE job_id = @id",
                    connection, transaction);
                parent.Parameters.AddWithValue("id", parentId);
                if (await parent.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is int parentState)
                {
                    states[parentId] = (JobState)parentState;
                }
            }
            if (states.Count != job.Parents.Count)
            {
                return EnqueueResult.UnknownParent;
            }
            foreach (var parentId in job.Parents)
            {
                var parentState = states[parentId];
                if (!parentState.IsTerminal())
                {
                    pendingParents.Add(parentId);
                }
                else if (job.Mode == DependencyMode.OnSuccess && parentState != JobState.Succeeded)
                {
                    cancelledByParent = parentState;
                }
            }
        }

        var state = cancelledByParent is not null ? JobState.Cancelled
            : pendingParents.Count > 0 ? JobState.AwaitingParent
            : JobState.Scheduled;

        await using var insert = Cmd(
            """
            INSERT INTO backwave.jobs
                (job_id, wire_name, payload, trace_context, queue, state, due_time, parents_remaining, mode,
                 terminal_at, terminal_cause, workflow_id)
            SELECT @id, @wire, @payload, @trace, @queue, @state, @due, @remaining, @mode, @terminalAt, @terminalCause, @workflowId
            WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = @id)
            """,
            connection, transaction);
        insert.Parameters.AddWithValue("id", job.JobId);
        insert.Parameters.AddWithValue("wire", job.WireName);
        insert.Parameters.Add("payload", SqlDbType.VarBinary, -1).Value = job.Payload.ToArray();
        insert.Parameters.Add("trace", SqlDbType.NVarChar, 450).Value = (object?)job.TraceContext ?? DBNull.Value;
        insert.Parameters.AddWithValue("queue", job.Queue);
        insert.Parameters.AddWithValue("state", (int)state);
        insert.Parameters.AddWithValue("due", job.DueTime);
        insert.Parameters.AddWithValue("remaining", pendingParents.Count);
        insert.Parameters.AddWithValue("mode", (int)job.Mode);
        insert.Parameters.Add("terminalAt", SqlDbType.DateTimeOffset).Value =
            cancelledByParent is not null ? now : DBNull.Value;
        insert.Parameters.Add("terminalCause", SqlDbType.NVarChar, -1).Value =
            cancelledByParent is not null ? ParentFailureCause(cancelledByParent.Value) : DBNull.Value;
        // Workflow membership (ADR 0023): the immutable scalar, stamped once here at enqueue; null for
        // an ordinary job. The Core never reads it — it lives entirely above the determinism boundary.
        insert.Parameters.Add("workflowId", SqlDbType.UniqueIdentifier).Value = (object?)workflowId ?? DBNull.Value;

        try
        {
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EnqueueResult.Duplicate;
            }
        }
        catch (SqlException exception) when (exception.Number is 2627 or 2601)
        {
            // Two concurrent inserts of the same JobId raced past the NOT EXISTS guard;
            // the primary key is the arbiter (the dialect's ON CONFLICT DO NOTHING).
            return EnqueueResult.Duplicate;
        }

        // Crash between the job row and its parent edges: rollback must leave neither (issue 0034).
        await FailpointAsync("enqueue", cancellationToken).ConfigureAwait(false);

        foreach (var parentId in pendingParents)
        {
            await using var edge = Cmd(
                "INSERT INTO backwave.job_parents (parent_id, child_id) VALUES (@parent, @child)",
                connection, transaction);
            edge.Parameters.AddWithValue("parent", parentId);
            edge.Parameters.AddWithValue("child", job.JobId);
            await edge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // Job Tags (ADR 0022): the enqueue-time set, in this same transaction so they are visible
        // exactly when the job is — and rolled back with it under Transactional Enqueue.
        await InsertTagsAsync(connection, transaction, job.JobId, job.Tags, cancellationToken).ConfigureAwait(false);

        // Transition Log (§5.12): the actual resulting state — Scheduled, AwaitingParent, or
        // Cancelled (an already-terminal parent resolved against an on-success child) — at Attempt 0,
        // in this same transaction (atomic with the job row, even under Transactional Enqueue).
        await RecordTransitionAsync(connection, transaction, job.JobId, state, attempt: 0, now, cancellationToken)
            .ConfigureAwait(false);
        return EnqueueResult.Ok;
    }

    // ── §5.2 Claim ──────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobRecord>> ClaimAsync(
        ClaimRequest request, CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("claim", JobsCollection);
        try
        {
            var (jobs, _) = await ClaimUntracedAsync(request, computeNextDue: false, cancellationToken)
                .ConfigureAwait(false);
            return jobs;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<ClaimResult> ClaimBatchAsync(
        ClaimRequest request, CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("claim", JobsCollection);
        try
        {
            // Idle-poll next-due: computed on the SAME connection right after the per-queue claims commit,
            // so it reads the post-claim committed snapshot. SQL Server has no Wake-Up Hint channel, so this
            // value is the sole latency mechanism for an idle backed-off fleet on this adapter.
            var (jobs, nextDue) = await ClaimUntracedAsync(request, computeNextDue: true, cancellationToken)
                .ConfigureAwait(false);
            return new ClaimResult(jobs, nextDue);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<(IReadOnlyList<JobRecord> Jobs, DateTimeOffset? NextDue)> ClaimUntracedAsync(
        ClaimRequest request, bool computeNextDue, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var maxJobs = Math.Min(request.MaxJobs, options.Bounds.MaxClaimBatch);
        var claimed = new List<JobRecord>();

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var queue in request.Queues)
        {
            if (claimed.Count >= maxJobs)
            {
                break;
            }

            // The retry unit is ONE Queue's transaction, never the whole loop. A claim commits per Queue,
            // so replaying the loop would re-run the Queues that already committed and throw away the
            // records they returned - those jobs stay Leased to this worker with their Attempt spent,
            // nothing executes them until the lease expires, and they keep counting against their Queue's
            // Concurrency Limit the whole time. Replaying only the transaction that lost costs the fleet
            // milliseconds instead.
            // The take is fixed here, BEFORE the attempt, so a replay asks for exactly what the lost
            // attempt asked for; a lost attempt commits nothing, so claimed is the same list either way.
            var take = maxJobs - claimed.Count;
            claimed.AddRange(await RetryOnDeadlockAsync(
                () => ClaimQueueAsync(connection, request, queue, take, cancellationToken), cancellationToken)
                .ConfigureAwait(false));
        }

        // Tags hydrate in one batched round-trip (ADR 0022) — but only when tags are actually in
        // use (issue 0169). T-SQL's OUTPUT forbids the correlated subquery the Postgres RETURNING
        // uses to fold tags into the claim, so SQL Server instead GATES the existing post-commit
        // hydration: under the no-tags configuration the job_tags table is empty, the gate skips the
        // round-trip entirely, and the claim hot path pays nothing. See TagsInUseAsync for the cheap,
        // sound presence signal.
        var tagged = claimed.Count == 0 || !await TagsInUseAsync(connection, cancellationToken).ConfigureAwait(false)
            ? claimed
            : await WithTagsAsync(connection, claimed, cancellationToken).ConfigureAwait(false);
        var nextDue = computeNextDue
            ? await NextDueAsync(connection, request, cancellationToken).ConfigureAwait(false)
            : null;
        return (tagged, nextDue);
    }

    // One Queue's claim, from the config read to the commit: the single transaction the bounded deadlock
    // retry replays. It runs on the caller's connection rather than opening its own, which a deadlock
    // leaves usable: SQL Server rolls the victim's transaction back whole and leaves its session open, the
    // driver zombies the SqlTransaction, and the await using scopes below close the reader and that
    // transaction before any replay begins - so the next attempt only has to begin a new transaction on a
    // connection that is still Open. Opening a fresh connection per Queue instead would charge every claim
    // in the fleet for a fault that is rare by construction.
    // Returns the Queue's claims in the contract's per-Queue (DueTime, enqueue) order; empty when the
    // Queue is Paused, has no free slot, or simply had nothing due.
    private async ValueTask<List<JobRecord>> ClaimQueueAsync(
        SqlConnection connection, ClaimRequest request, string queue, int take,
        CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Concurrency Limit (I3) and Paused flag (§5.8) live in one row: lock it so concurrent
        // claimers of a limited Queue serialize on the slot count and a concurrent Pause is observed
        // atomically. A Queue recently observed unlimited AND unpaused skips this round-trip and the
        // lock entirely (issue 0170) - the common case pays nothing; see _unlimitedQueues.
        var slots = int.MaxValue;
        var paused = false;
        int? configured = null;
        if (!IsCachedUnlimited(queue))
        {
            // Serialize claim-vs-first-config on a key that exists BEFORE the row does (issue 0193):
            // the UPDLOCK below does not reliably serialize against the FIRST pause/limit when no
            // queue_limits row exists yet, so an in-flight claim could over-claim past a first-ever
            // limit or slip past a first-ever pause. The app lock (below) is taken by both this read
            // path and the operator setters, so they serialize with no row present. Scoped to the
            // read path: a cached unlimited, unpaused Queue (issue 0170) skips this block and pays nothing.
            await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
            // Capture the generation BEFORE the read so a concurrent operator change (which bumps it)
            // is detected when we go to publish the stamp below (issue 0170).
            var generation = Interlocked.Read(ref _queueConfigGeneration);
            await using (var limit = Cmd(
                "SELECT max_concurrent, paused FROM backwave.queue_limits WITH (UPDLOCK, ROWLOCK) WHERE queue = @queue",
                connection, transaction))
            {
                limit.Parameters.AddWithValue("queue", queue);
                await using var reader = await limit.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    configured = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                    paused = reader.GetBoolean(1);
                }
            }
            CacheQueueConfig(queue, configured, paused, generation);
        }
        if (paused)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return []; // a Paused Queue yields nothing to Claim (§5.8)
        }
        if (configured is { } limitValue)
        {
            await using var leased = Cmd(
                "SELECT count(*) FROM backwave.jobs WHERE queue = @queue AND state = 2",
                connection, transaction);
            leased.Parameters.AddWithValue("queue", queue);
            if (await leased.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not int inUse)
            {
                throw Invariant.Halt(
                    InvariantTrigger.LeasedCountAggregateNull,
                    $"The leased-count aggregate for queue '{queue}' returned no value; COUNT(*) always returns one.");
            }
            slots = limitValue - inUse;
        }
        if (slots <= 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return [];
        }

        // The single contended operation: UPDLOCK/READPAST is the dialect's skip-locked.
        //
        // Transition Log (§5.12): one Leased entry per claimed job at its post-claim Attempt, in the
        // same batch and transaction as the lease write. The entries go in while the candidates hold
        // only U locks, before the UPDATE takes X - see the note in ExpireLeasesUntracedAsync.
        var recordTransitions = _historyPolicy != JobHistoryPolicy.Off;
        await using var claim = Cmd(
            $"""
            {DeclareTransitionBatch}
            INSERT INTO @batch (job_id, state, attempt, detail)
            SELECT TOP (@take) job_id, 2, attempt + 1, NULL
            FROM backwave.jobs WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE queue = @queue AND state = 0 AND due_time <= @now
            ORDER BY due_time, [sequence];

            {(recordTransitions ? InsertTransitionsFromBatch : "")}

            UPDATE j
            SET state = 2, attempt = j.attempt + 1, lease_owner = @worker, lease_expiry = @expiry
            OUTPUT inserted.job_id, inserted.wire_name, inserted.payload, inserted.queue,
                   inserted.state, inserted.due_time, inserted.attempt, inserted.lease_owner,
                   inserted.lease_expiry, inserted.cancel_requested, inserted.terminal_at,
                   inserted.terminal_cause, inserted.schedule_id, inserted.parents_remaining,
                   inserted.mode, inserted.trace_context, inserted.[sequence], inserted.workflow_id,
                   inserted.retry_cause
            FROM @batch c
            INNER LOOP JOIN backwave.jobs j ON j.job_id = c.job_id;
            """,
            connection, transaction);
        claim.Parameters.AddWithValue("queue", queue);
        claim.Parameters.AddWithValue("now", request.Now);
        claim.Parameters.AddWithValue("take", Math.Min(take, slots));
        claim.Parameters.AddWithValue("worker", request.WorkerId);
        claim.Parameters.AddWithValue("expiry", request.Now + request.LeaseDuration);
        var queueClaims = new List<JobRecord>();
        var maxNewOrdinal = -1L;
        await using (var reader = await claim.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            if (recordTransitions)
            {
                maxNewOrdinal = await ReadMaxOrdinalAsync(reader, cancellationToken).ConfigureAwait(false);
                await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var job = ReadJob(reader);
                if (job.State != JobState.Leased || !string.Equals(job.LeaseOwner, request.WorkerId, StringComparison.Ordinal))
                {
                    throw Invariant.Halt(
                        InvariantTrigger.ClaimedRowNotLeasedToWorker,
                        $"Claim returned job {job.JobId} in state {job.State} leased to '{job.LeaseOwner}'; the same statement had just set Leased to '{request.WorkerId}'.");
                }
                queueClaims.Add(job);
            }
        }
        // Crash after the lease write, before commit: rollback must un-lease every row (issue 0034).
        await FailpointAsync("claim", cancellationToken).ConfigureAwait(false);
        await PruneTransitionsAsync(
            connection, transaction, maxNewOrdinal,
            () => JsonSerializer.Serialize(queueClaims.Select(j => new TransitionRow(j.JobId, (int)JobState.Leased, j.Attempt, null)).ToArray()),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // OUTPUT does not guarantee order; the contract's per-Queue (DueTime, enqueue
        // order) does (§5.2). Never re-sort across Queues - orderedCandidateQueues
        // is the Dispatch Policy's decision, already final.
        return [.. queueClaims.OrderBy(j => j.DueTime).ThenBy(j => j.Sequence)];
    }

    // The earliest future instant a currently-empty claim could begin returning work through time alone,
    // for idle-poll backoff. Read on the connection the per-queue claims just committed on (no active
    // transaction, so it sees the post-claim committed snapshot). A served, non-paused queue that still
    // holds a due-now Scheduled job (withheld by a concurrency limit or the batch cap) reports Now, so the
    // caller keeps the floor cadence; otherwise the earliest future Scheduled due time across served,
    // non-paused queues, or null when none is scheduled. Advisory only, never a correctness input.
    private async ValueTask<DateTimeOffset?> NextDueAsync(
        SqlConnection connection, ClaimRequest request, CancellationToken cancellationToken)
    {
        if (request.Queues.Count == 0)
        {
            return null;
        }
        // A queue is paused only when its queue_limits row sets paused = 1; absent row = not paused.
        var queueParams = string.Join(", ", request.Queues.Select((_, i) => $"@q{i}"));
        await using var cmd = Cmd(
            $"""
            SELECT TOP (1) j.due_time
            FROM backwave.jobs j
            LEFT JOIN backwave.queue_limits ql ON ql.queue = j.queue
            WHERE j.state = 0 AND j.queue IN ({queueParams}) AND COALESCE(ql.paused, 0) = 0
            ORDER BY j.due_time
            """,
            connection);
        for (var i = 0; i < request.Queues.Count; i++)
        {
            cmd.Parameters.AddWithValue($"q{i}", request.Queues[i]);
        }
        if (await cmd.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not DateTimeOffset earliest)
        {
            return null; // nothing scheduled in any served, non-paused queue
        }
        // Due now but withheld (concurrency limit or batch cap): clamp to Now so the poller does not back off.
        return earliest <= request.Now ? request.Now : earliest;
    }

    // Reports whether any Tag is in use, gating the post-commit hydration round-trip so the no-tags
    // configuration pays nothing (issue 0169). The signal latches true the first time a Tag is seen
    // or written; while false it runs one EXISTS probe at most once per TagsProbeRefreshMs, amortized
    // across every claim in the window. STALENESS BOUND: a Tag first written on ANOTHER process is
    // reflected within TagsProbeRefreshMs; a Tag written on THIS process latches the signal at once.
    private async ValueTask<bool> TagsInUseAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (_tagsInUse)
        {
            return true;
        }
        var lastProbe = Interlocked.Read(ref _tagsProbeTicks);
        if (lastProbe != 0 && Environment.TickCount64 - lastProbe < TagsProbeRefreshMs)
        {
            return false; // recently probed empty — skip the round-trip
        }
        Interlocked.Exchange(ref _tagsProbeTicks, Environment.TickCount64);
        await using var probe = Cmd("SELECT TOP 1 1 FROM backwave.job_tags", connection);
        var present = await probe.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
        if (present)
        {
            _tagsInUse = true;
        }
        return present;
    }

    // True when a claim recently observed this Queue unlimited AND unpaused under the CURRENT config
    // generation, so the queue_limits round-trip + UPDLOCK may be skipped (issue 0170). A stamp from a
    // superseded generation, an aged-out stamp, or no stamp all fall through to a fresh read.
    private bool IsCachedUnlimited(string queue)
        => _unlimitedQueues.TryGetValue(queue, out var stamp)
           && stamp.Generation == Interlocked.Read(ref _queueConfigGeneration)
           && Environment.TickCount64 - stamp.Ticks < QueueLimitRefreshMs;

    // Publishes an "unlimited, unpaused" stamp tagged with the generation observed before the read; a
    // limited or paused Queue is simply not stamped, so it keeps re-reading under lock. If an operator
    // change committed on THIS process since that generation was captured, the stamp is born stale and
    // IsCachedUnlimited ignores it — no removal, hence no removal race (issue 0170).
    private void CacheQueueConfig(string queue, int? configured, bool paused, long observedGeneration)
    {
        if (configured is null && !paused)
        {
            _unlimitedQueues[queue] = new QueueConfigStamp(observedGeneration, Environment.TickCount64);
        }
    }

    // An operator pause/resume or limit change on THIS process bumps the config generation, immediately
    // staling every unlimited stamp — including one an in-flight claim publishes afterward from the old
    // state — so the next claim re-reads the row under lock (issue 0170).
    private void InvalidateQueueConfig() => Interlocked.Increment(ref _queueConfigGeneration);

    // Serializes claim-vs-first-config on a per-Queue application lock that exists before the
    // queue_limits row does (issue 0193). UPDLOCK on a not-yet-existent row does not RELIABLY serialize
    // against the FIRST pause/limit — the phantom key-range lock it takes is plan-dependent, so a claim
    // can read "unlimited/unpaused" and still over-claim past a first-ever limit or slip a first-ever
    // pause. sp_getapplock keys on a hash of the Queue name (queue is nvarchar(450), past the 255-char
    // resource limit; a hash collision merely over-serializes two Queues, never under-locks) and is held
    // to end of transaction. Taken by the claim read path and both operator setters, so they serialize
    // even with no row present.
    private async Task AcquireQueueConfigLockAsync(
        SqlConnection connection, SqlTransaction transaction, string queue, CancellationToken cancellationToken)
    {
        await using var applock = Cmd(
            """
            DECLARE @resource nvarchar(64) = CONVERT(nvarchar(64), HASHBYTES('SHA2_256', @queue), 2);
            DECLARE @rc int;
            EXEC @rc = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            SELECT @rc;
            """,
            connection, transaction);
        applock.Parameters.AddWithValue("queue", queue);
        var code = (int)(await applock.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        // 0 granted, 1 granted after waiting. -1 timeout and -3 deadlock victim are legal contention
        // outcomes, so they surface as the transient fault the pump already retries. Anything else
        // (-2 cancelled, -999 parameter/other error) means the lock was never taken and the claim that
        // follows would read queue config unserialized.
        if (code is -1 or -3)
        {
            throw new TimeoutException(
                $"The queue-config application lock for '{queue}' was not granted (sp_getapplock returned {code}).");
        }
        if (code < 0)
        {
            throw Invariant.Halt(
                InvariantTrigger.ApplicationLockNotAcquired,
                $"sp_getapplock returned {code} for the queue-config lock on '{queue}', so the lock was never taken.");
        }
    }

    // ── §5.6 ReportOutcome ──────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<OutcomeResult> ReportOutcomeAsync(
        Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now,
        string? failureDetail = null,
        JobTags? addedTags = null,
        ReadOnlyMemory<byte>? output = null,
        CancellationToken cancellationToken = default)
    {
        var operation = outcome switch
        {
            JobOutcome.Success => "complete",
            JobOutcome.Failure => "fail",
            _ => "report_outcome",
        };
        using var activity = SqlServerDiagnostics.StartStore(operation, JobsCollection);
        try
        {
            return await RetryOnDeadlockAsync(
                () => ReportOutcomeUntracedAsync(
                    jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<OutcomeResult> ReportOutcomeUntracedAsync(
        Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now,
        string? failureDetail = null,
        JobTags? addedTags = null,
        ReadOnlyMemory<byte>? output = null,
        CancellationToken cancellationToken = default)
    {
        // Job Output (ADR 0026) rides the same fence but persists ONLY on a Success outcome (every
        // other outcome — including a graceful Failure — writes none) and is independent of Job
        // History Policy. Over MaxOutputBytes it is REJECTED loudly, never truncated (a clipped blob
        // is undeserializable). The check precedes any write, so an over-limit write leaves the store
        // untouched (Effect-Once). On a fenced-out outcome the SET clause simply never runs, so the
        // buffered blob is discarded with the rest of the write — no split-brain from a stale node.
        var writeOutput = outcome is JobOutcome.Success && output is { } blob;
        if (writeOutput && output!.Value.Length > options.Bounds.MaxOutputBytes)
        {
            throw new JobOutputTooLargeException(jobId, output.Value.Length, options.Bounds.MaxOutputBytes);
        }
        // The Tag delta is held to the same rule: an over-long key or value is REJECTED before any
        // write (and ahead of the sized nvarchar bind that would otherwise clip it), never truncated.
        if (options.Bounds.FindOverLengthTag(addedTags) is { } overLength)
        {
            throw new JobTagTooLongException(jobId, overLength, options.Bounds.MaxTagKeyLength, options.Bounds.MaxTagValueLength);
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var (sql, configure) = outcome switch
        {
            JobOutcome.Success =>
                ("state = 3, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, terminal_at = @now"
                 + (writeOutput ? ", output = @output" : string.Empty),
                    (Action<SqlCommand>)(command =>
                    {
                        if (writeOutput)
                        {
                            command.Parameters.Add("output", SqlDbType.VarBinary, -1).Value = output!.Value.ToArray();
                        }
                    })),
            // A Failure reads cancel_requested from the row it updates: with a cancel pending the job
            // ends Cancelled, whatever the Core asked for, and keeps its due_time and retry_cause.
            JobOutcome.Failure { NextDueTime: { } retryAt } =>
                ("state = CASE WHEN cancel_requested = 1 THEN 4 ELSE 0 END, " +
                 "due_time = CASE WHEN cancel_requested = 1 THEN due_time ELSE @retryAt END, " +
                 "lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, " +
                 "retry_cause = CASE WHEN cancel_requested = 1 THEN retry_cause ELSE 1 END, " +
                 "terminal_at = CASE WHEN cancel_requested = 1 THEN @now ELSE terminal_at END, " +
                 "terminal_cause = CASE WHEN cancel_requested = 1 THEN @cancelCause ELSE terminal_cause END",
                    command =>
                    {
                        command.Parameters.AddWithValue("retryAt", retryAt);
                        command.Parameters.AddWithValue("cancelCause", LeaseEnd.FailedWithACancel(attempt).Cause);
                    }),
            JobOutcome.Failure failure =>
                ("state = CASE WHEN cancel_requested = 1 THEN 4 ELSE 5 END, " +
                 "lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, terminal_at = @now, " +
                 "terminal_cause = CASE WHEN cancel_requested = 1 THEN @cancelCause ELSE @cause END",
                    command =>
                    {
                        command.Parameters.AddWithValue("cause", failure.Error);
                        command.Parameters.AddWithValue("cancelCause", LeaseEnd.FailedWithACancel(attempt).Cause);
                    }),
            JobOutcome.Cancelled cancelled =>
                ("state = 4, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, " +
                 "terminal_at = @now, terminal_cause = @cause",
                    command => command.Parameters.AddWithValue("cause", cancelled.Cause)),
            JobOutcome.Unroutable unroutable =>
                ("state = 6, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, terminal_at = @now, " +
                 "terminal_cause = @cause",
                    command => command.Parameters.AddWithValue("cause", unroutable.Reason)),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var update = Cmd(
            $"""
            UPDATE backwave.jobs SET {sql}
            OUTPUT inserted.state
            WHERE job_id = @id AND state = 2 AND lease_owner = @worker AND attempt = @attempt
              AND lease_expiry > @now
            """,
            connection, transaction);
        update.Parameters.AddWithValue("id", jobId);
        update.Parameters.AddWithValue("worker", workerId);
        update.Parameters.AddWithValue("attempt", attempt);
        update.Parameters.AddWithValue("now", now);
        configure(update);

        if (await update.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not int newState)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return OutcomeResult.StaleLease; // the (workerId, attempt) fence
        }

        // Job Tags delta (ADR 0022): the runtime Tags the handler buffered ride the SAME fenced
        // transaction — applied only because the fence held, discarded with a fenced-out (StaleLease)
        // outcome above. Effect-Once; set semantics make re-adding an identical Tag a no-op.
        if (addedTags is { Count: > 0 })
        {
            await InsertTagsAsync(connection, transaction, jobId, addedTags, cancellationToken).ConfigureAwait(false);
        }

        // Transition Log (§5.12): the resulting state at this Attempt (the claim already counted
        // it, so the outcome does not change it), atomic with the outcome write. Failure Detail
        // rides only the failing transition; every other outcome records null.
        await RecordTransitionAsync(
            connection, transaction, jobId, (JobState)newState, attempt, now, cancellationToken,
            failureDetail: outcome is JobOutcome.Failure ? failureDetail : null)
            .ConfigureAwait(false);

        if (((JobState)newState).IsTerminal())
        {
            // Crash after the terminal write, before the latch cascade: rollback must leave the
            // parent non-terminal and every child latch un-decremented (issue 0034, invariant I2).
            await FailpointAsync("report-outcome", cancellationToken).ConfigureAwait(false);
            await ResolveChildLatchesAsync(connection, transaction, jobId, (JobState)newState, now, cancellationToken)
                .ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return LeaseEnd.Answer(outcome, (JobState)newState);
    }

    // ── §5.6b ReportOutcomes (batch) ─────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("report_outcomes", JobsCollection);
        try
        {
            return await RetryOnDeadlockAsync(
                () => ReportOutcomesUntracedAsync(batch, now, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesUntracedAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // Empty batch applies nothing — no transaction needed.
        if (batch.Count == 0)
        {
            return [];
        }

        // Job Output (ADR 0026): over MaxOutputBytes is REJECTED loudly, never truncated. The check
        // spans the WHOLE batch and precedes ANY write, so an over-limit row leaves the store
        // untouched (Effect-Once). Output rides the fence only on a Success outcome.
        foreach (var row in batch)
        {
            if (row.Outcome is JobOutcome.Success && row.Output is { } blob
                && blob.Length > options.Bounds.MaxOutputBytes)
            {
                throw new JobOutputTooLargeException(row.JobId, blob.Length, options.Bounds.MaxOutputBytes);
            }
            if (options.Bounds.FindOverLengthTag(row.AddedTags) is { } overLength)
            {
                throw new JobTagTooLongException(row.JobId, overLength, options.Bounds.MaxTagKeyLength, options.Bounds.MaxTagValueLength);
            }
        }

        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The set-valued payload, serialized once as JSON and unpacked by OPENJSON below: each row's
        // fence keys (worker, attempt) plus its COMPUTED target state and the per-state columns
        // (terminal instant, cause, retry due-time). Output blobs and Tag deltas stay OUT of this
        // vector — the few rows carrying them get a per-row write inside the same transaction, so the
        // common pure-drain row rides the batch UPDATE alone.
        var count = batch.Count;
        var rows = new OutcomeRow[count];
        for (var i = 0; i < count; i++)
        {
            var row = batch[i];
            // Success → Succeeded (3, terminal now); Failure with a retry instant → Scheduled (0, due
            // then, NOT terminal); Failure at the ceiling → Dead-Lettered (5); Cancelled → 4; Unroutable
            // → Quarantined (6). The cause rides terminal failures/cancel/unroutable; due rides retry.
            (int State, string? Cause, DateTimeOffset? Due, DateTimeOffset? TerminalAt) target = row.Outcome switch
            {
                JobOutcome.Success => (3, null, null, now),
                JobOutcome.Failure { NextDueTime: { } retryAt } => (0, null, retryAt, null),
                JobOutcome.Failure failure => (5, failure.Error, null, now),
                JobOutcome.Cancelled cancelled => (4, cancelled.Cause, null, now),
                JobOutcome.Unroutable unroutable => (6, unroutable.Reason, null, now),
                _ => throw new ArgumentOutOfRangeException(nameof(batch)),
            };
            // Failure Detail rides only a failing transition, and only on the full history rung.
            var detail = row.Outcome is JobOutcome.Failure && _historyPolicy == JobHistoryPolicy.TransitionsAndFailureDetail
                ? options.Bounds.ClampFailureDetail(row.FailureDetail)
                : null;
            var cancelCause = row.Outcome is JobOutcome.Failure ? LeaseEnd.FailedWithACancel(row.Attempt).Cause : null;
            rows[i] = new OutcomeRow(
                row.JobId, row.WorkerId, row.Attempt, target.State, target.Cause, target.Due, target.TerminalAt, detail,
                cancelCause);
        }
        var payload = JsonSerializer.Serialize(rows);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // One fenced batch: OPENJSON unpacks the payload into a set, and the WHERE applies the
        // per-(worker, attempt) Effect-Once fence to every row INDEPENDENTLY. A row whose lease is no
        // longer live simply fails to join and changes nothing (StaleLease). The fenced rows go into
        // @batch under UPDLOCK, so they hold only U locks until the UPDATE. The UPDATE returns each
        // applied row via OUTPUT, keyed by job id. due_time moves only for a retry row (COALESCE keeps
        // it for everyone else); cancel_requested clears on every row, since the lease ends.
        // terminal_at/terminal_cause carry per-row (null for a retry). retry_cause records a
        // handler-failure retry and is left alone on every terminal row. A Failure row whose job has
        // cancel_requested set, read under the same UPDLOCK as the fence, enters @batch as Cancelled.
        //
        // Transition Log (§5.12): one entry per fenced row for its resulting state at this Attempt,
        // written between the fence and the UPDATE - see the note in ExpireLeasesUntracedAsync. The
        // history policy Off appends nothing.
        var matched = new Dictionary<Guid, int>();
        var recordTransitions = _historyPolicy != JobHistoryPolicy.Off;
        var maxNewOrdinal = -1L;
        // The payload leads the join and INNER LOOP JOIN pins the shape, so this seeks the clustered
        // PK once per row and locks only the batch's own jobs. Left to itself the optimizer reads no
        // cardinality from OPENJSON or from a VALUES list, picks a merge join over a full scan of
        // backwave.jobs, and takes a U lock on every row it passes. Two concurrent writers each
        // holding rows the other must scan past then deadlock (§5.5).
        await using (var update = Cmd(
            $"""
            DECLARE @batch TABLE (
                job_id uniqueidentifier PRIMARY KEY, state int, attempt int, detail nvarchar(max),
                cause nvarchar(max), due datetimeoffset, terminal_at datetimeoffset);
            INSERT INTO @batch (job_id, state, attempt, detail, cause, due, terminal_at)
            SELECT d.job_id,
                CASE WHEN j.cancel_requested = 1 AND d.cancel_cause IS NOT NULL THEN 4 ELSE d.state END,
                d.attempt, d.detail,
                CASE WHEN j.cancel_requested = 1 AND d.cancel_cause IS NOT NULL THEN d.cancel_cause ELSE d.cause END,
                CASE WHEN j.cancel_requested = 1 AND d.cancel_cause IS NOT NULL THEN NULL ELSE d.due END,
                CASE WHEN j.cancel_requested = 1 AND d.cancel_cause IS NOT NULL THEN @now ELSE d.terminal_at END
            FROM OPENJSON(@payload)
                WITH (job_id uniqueidentifier '$.JobId', worker nvarchar(450) '$.WorkerId',
                      attempt int '$.Attempt', state int '$.State', cause nvarchar(max) '$.Cause',
                      due datetimeoffset '$.Due', terminal_at datetimeoffset '$.TerminalAt',
                      detail nvarchar(max) '$.Detail', cancel_cause nvarchar(max) '$.CancelCause') d
            INNER LOOP JOIN backwave.jobs j WITH (UPDLOCK, ROWLOCK) ON j.job_id = d.job_id
            WHERE j.state = 2 AND j.lease_owner = d.worker AND j.attempt = d.attempt
              AND j.lease_expiry > @now;

            {(recordTransitions ? InsertTransitionsFromBatch : "")}

            UPDATE j
            SET state = d.state,
                lease_owner = NULL,
                lease_expiry = NULL,
                terminal_at = d.terminal_at,
                terminal_cause = d.cause,
                due_time = COALESCE(d.due, j.due_time),
                cancel_requested = 0,
                retry_cause = CASE WHEN d.state = 0 THEN 1 ELSE j.retry_cause END
            OUTPUT inserted.job_id, inserted.state
            FROM @batch d
            INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id;
            """,
            connection, transaction))
        {
            update.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
            update.Parameters.AddWithValue("now", now);
            await using var reader = await update.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (recordTransitions)
            {
                maxNewOrdinal = await ReadMaxOrdinalAsync(reader, cancellationToken).ConfigureAwait(false);
                await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                matched[reader.GetGuid(0)] = reader.GetInt32(1);
            }
        }
        await PruneTransitionsAsync(
            connection, transaction, maxNewOrdinal,
            () => JsonSerializer.Serialize(rows.Where(r => matched.ContainsKey(r.JobId)).ToArray()),
            cancellationToken).ConfigureAwait(false);

        // Output and Tag deltas land ONLY for matched rows — a fenced-out (StaleLease) row leaves
        // nothing a stale node buffered. Output persists only on a Success outcome; Tags union onto
        // the job's existing tags (set semantics, so an identical tag is a no-op). Both ride this
        // same fenced transaction, keeping the common drain row a pure batch UPDATE.
        foreach (var row in batch)
        {
            if (!matched.ContainsKey(row.JobId))
            {
                continue;
            }
            if (row.Outcome is JobOutcome.Success && row.Output is { } blob)
            {
                await using var setOutput = Cmd(
                    "UPDATE backwave.jobs SET output = @output WHERE job_id = @id", connection, transaction);
                setOutput.Parameters.AddWithValue("id", row.JobId);
                setOutput.Parameters.Add("output", SqlDbType.VarBinary, -1).Value = blob.ToArray();
                await setOutput.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            if (row.AddedTags is { Count: > 0 } addedTags)
            {
                await InsertTagsAsync(connection, transaction, row.JobId, addedTags, cancellationToken).ConfigureAwait(false);
            }
        }

        // First-level child-latch resolution for the matched TERMINAL ids only (a retry row stays
        // non-terminal and gates nothing). One lookup finds the few terminal parents that actually
        // gate a Dependency; the existing per-parent cascade then resolves each recursively, so a deep
        // dependency graph stays correct. The common no-children batch adds zero per-job statements.
        var terminalIds = new List<Guid>();
        foreach (var (jobId, state) in matched)
        {
            if (((JobState)state).IsTerminal())
            {
                terminalIds.Add(jobId);
            }
        }
        if (terminalIds.Count > 0)
        {
            // Crash after the terminal write, before the latch cascade: rollback must leave every
            // parent non-terminal and every child latch un-resolved (issue 0034, invariant I2). Kept a
            // separate statement from the UPDATE so the failpoint seam survives at BATCH granularity.
            await FailpointAsync("report-outcome", cancellationToken).ConfigureAwait(false);

            var parents = new List<Guid>();
            foreach (var slice in terminalIds.Chunk(MaxIdsPerCommand))
            {
                await using var withChildren = Cmd(
                    $"SELECT DISTINCT parent_id FROM backwave.job_parents WHERE parent_id IN ({ParameterList("p", slice.Length)})",
                    connection, transaction);
                AddIdList(withChildren, "p", slice);
                await using var reader = await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(reader.GetGuid(0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else (issue 0032)
            foreach (var parentId in parents)
            {
                if (!matched.TryGetValue(parentId, out var parentState))
                {
                    throw Invariant.Halt(
                        InvariantTrigger.ParentJobMissingFromBatch,
                        $"Parent job {parentId} came back from a lookup restricted to this batch's own terminal ids, yet it is absent from that batch.");
                }
                await ResolveChildLatchesAsync(
                    connection, transaction, parentId, (JobState)parentState, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // One result per input row, in input order, keyed by job id: matched ⇒ the answer for the state it
        // wrote, else StaleLease.
        var results = new OutcomeReportResult[count];
        for (var i = 0; i < count; i++)
        {
            results[i] = new OutcomeReportResult(
                batch[i].JobId,
                matched.TryGetValue(batch[i].JobId, out var state)
                    ? LeaseEnd.Answer(batch[i].Outcome, (JobState)state)
                    : OutcomeResult.StaleLease);
        }
        return results;
    }

    // The set-valued payload row for the batch UPDATE, serialized to JSON and unpacked by OPENJSON.
    // Property names are the OPENJSON '$.X' paths above; the CLR types map to the WITH column types.
    private sealed record OutcomeRow(
        Guid JobId, string WorkerId, int Attempt, int State, string? Cause,
        DateTimeOffset? Due, DateTimeOffset? TerminalAt, string? Detail, string? CancelCause);

    /// <summary>
    /// The latch (invariant I2), inside the same transaction as the terminal transition.
    /// Deleting the edge claims it: each parent-child edge resolves exactly once.
    /// </summary>
    private async Task ResolveChildLatchesAsync(
        SqlConnection connection, SqlTransaction transaction,
        Guid parentId, JobState parentState, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var work = new Stack<(Guid ParentId, JobState ParentState)>();
        work.Push((parentId, parentState));

        while (work.Count > 0)
        {
            var (currentParent, currentState) = work.Pop();

            var children = new List<Guid>();
            await using (var edges = Cmd(
                "DELETE FROM backwave.job_parents OUTPUT deleted.child_id WHERE parent_id = @parent",
                connection, transaction))
            {
                edges.Parameters.AddWithValue("parent", currentParent);
                await using var reader = await edges.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    children.Add(reader.GetGuid(0));
                }
            }

            // Lock the child rows in a single deterministic id order — the same order the
            // enqueue path locks parent sets — so two transactions over overlapping rows can
            // never acquire locks in opposite orders and deadlock (issue 0032). Ordering only;
            // the latch-cascade semantics below are unchanged.
            children.Sort();

            foreach (var childId in children)
            {
                int childState, remaining, mode, childAttempt;
                await using (var child = Cmd(
                    "SELECT state, parents_remaining, mode, attempt FROM backwave.jobs WITH (UPDLOCK, ROWLOCK) WHERE job_id = @id",
                    connection, transaction))
                {
                    child.Parameters.AddWithValue("id", childId);
                    await using var reader = await child.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.DanglingGatingEdge,
                            $"Gating edge {currentParent} -> {childId} named a child job row that does not exist; the job_parents foreign key forbids it.");
                    }
                    (childState, remaining, mode, childAttempt) =
                        (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
                }
                if ((JobState)childState != JobState.AwaitingParent)
                {
                    continue; // already cancelled via another failed parent
                }

                if ((DependencyMode)mode == DependencyMode.OnSuccess && currentState != JobState.Succeeded)
                {
                    await using var cancel = Cmd(
                        """
                        UPDATE backwave.jobs
                        SET state = 4, parents_remaining = 0, terminal_at = @now, terminal_cause = @cause
                        WHERE job_id = @id
                        """,
                        connection, transaction);
                    cancel.Parameters.AddWithValue("id", childId);
                    cancel.Parameters.AddWithValue("now", now);
                    cancel.Parameters.AddWithValue("cause", ParentFailureCause(currentState));
                    var cancelled = await cancel.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                    if (cancelled != 1)
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.UnexpectedAffectedRowCount,
                            $"Cancelling gated child {childId} affected {cancelled} rows; the row is held under UPDLOCK by this transaction, so exactly 1 is the only possible count.");
                    }
                    await RecordTransitionAsync(connection, transaction, childId, JobState.Cancelled, childAttempt, now, cancellationToken)
                        .ConfigureAwait(false);
                    work.Push((childId, JobState.Cancelled)); // cascade
                    continue;
                }

                await using var resolve = Cmd(
                    remaining - 1 > 0
                        ? "UPDATE backwave.jobs SET parents_remaining = parents_remaining - 1 WHERE job_id = @id"
                        : """
                          UPDATE backwave.jobs
                          SET state = 0, parents_remaining = 0,
                              due_time = CASE WHEN due_time > @now THEN due_time ELSE @now END
                          WHERE job_id = @id
                          """,
                    connection, transaction);
                resolve.Parameters.AddWithValue("id", childId);
                if (remaining - 1 <= 0)
                {
                    resolve.Parameters.AddWithValue("now", now);
                }
                var resolved = await resolve.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                if (resolved != 1)
                {
                    throw Invariant.Halt(
                        InvariantTrigger.UnexpectedAffectedRowCount,
                        $"Resolving the latch on gated child {childId} affected {resolved} rows; the row is held under UPDLOCK by this transaction, so exactly 1 is the only possible count.");
                }
                // Only the latch RELEASE (last parent terminal → Scheduled) is a state change worth
                // a transition; a mere decrement keeps the child in AwaitingParent (§5.12).
                if (remaining - 1 <= 0)
                {
                    await RecordTransitionAsync(connection, transaction, childId, JobState.Scheduled, childAttempt, now, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    private static string ParentFailureCause(JobState parentState) => $"parent-failure:{parentState}";

    // ── §5.4 Heartbeat ──────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<HeartbeatResult>> HeartbeatAsync(
        string workerId, IReadOnlyList<Guid> jobIds, TimeSpan leaseDuration, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (jobIds.Count == 0)
        {
            return [];
        }

        // The driver heartbeats every executing job at once, and a worker's pool has no ceiling, so
        // the id set can pass the 2,100-parameter limit of one statement. It rides in as one JSON
        // parameter and OPENJSON unpacks it, with INNER LOOP JOIN pinning the seek per row as the
        // relinquish path does.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            UPDATE j
            SET lease_expiry = @expiry
            OUTPUT inserted.job_id, inserted.cancel_requested
            FROM OPENJSON(@ids) WITH (job_id uniqueidentifier '$') d
            INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
            WHERE j.state = 2 AND j.lease_owner = @worker AND j.lease_expiry > @now
            """,
            connection);
        command.Parameters.AddWithValue("expiry", now + leaseDuration);
        command.Parameters.Add("ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(jobIds);
        command.Parameters.AddWithValue("worker", workerId);
        command.Parameters.AddWithValue("now", now);

        var renewed = new Dictionary<Guid, bool>();
        await using (var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                renewed[reader.GetGuid(0)] = reader.GetBoolean(1);
            }
        }

        return [.. jobIds.Select(id => renewed.TryGetValue(id, out var cancelRequested)
            ? new HeartbeatResult(id, Renewed: true, cancelRequested)
            : new HeartbeatResult(id, Renewed: false, CancelRequested: false))];
    }

    // ── §5.5 ExpireLeases ───────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<int> ExpireLeasesAsync(
        DateTimeOffset now, int maxJobs, IReadOnlyList<string> queues, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("expire_leases", JobsCollection);
        try
        {
            return await RetryOnDeadlockAsync(
                () => ExpireLeasesUntracedAsync(now, maxJobs, queues, disposition, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<int> ExpireLeasesUntracedAsync(
        DateTimeOffset now, int maxJobs, IReadOnlyList<string> queues, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        if (queues.Count == 0)
        {
            return 0;
        }

        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // READPAST makes concurrent sweeps dispose disjoint sets: exactly-once disposal.
        // Scoped to the caller's served Queues so each group applies its own policy (§5.5).
        var queueParams = string.Join(", ", queues.Select((_, i) => $"@q{i}"));
        var expired = new List<(Guid JobId, int Attempt, bool CancelRequested)>();
        await using (var select = Cmd(
            $"""
            SELECT TOP (@max) job_id, attempt, cancel_requested
            FROM backwave.jobs WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE state = 2 AND lease_expiry <= @now AND queue IN ({queueParams})
            ORDER BY lease_expiry
            """,
            connection, transaction))
        {
            select.Parameters.AddWithValue("now", now);
            select.Parameters.AddWithValue("max", maxJobs);
            for (var i = 0; i < queues.Count; i++)
            {
                select.Parameters.AddWithValue($"q{i}", queues[i]);
            }
            await using var reader = await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                expired.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetBoolean(2)));
            }
        }

        // Partition by the disposition (pure data): retry at a backoff instant, or end the job,
        // Cancelled when a cancel is pending and Dead-Lettered at the ceiling.
        //
        // Transition Log (§5.12): one entry per expired job for its resulting state -
        // Scheduled, Cancelled, or DeadLettered - at its post-claim Attempt
        // (expiry counts as the already-claimed Attempt), atomic with the disposition writes.
        // Batched, so a wide sweep does not undo the two set-based UPDATEs below with one
        // insert per job. Each job appears once here (job_id is the key), so its ordinal holds.
        // Built in this same pass, because the ceiling is the policy's answer and asking it
        // twice for one job invites two answers.
        var retries = new List<RetryRow>();
        var ended = new List<EndedRow>();
        var transitions = new List<(Guid JobId, JobState State, int Attempt, string? FailureDetail)>(expired.Count);
        foreach (var (jobId, attempt, cancelRequested) in expired)
        {
            switch (LeaseEnd.Expire(attempt, cancelRequested, now, disposition))
            {
                case LeaseEnd.Retry retry:
                    retries.Add(new RetryRow(jobId, retry.DueTime));
                    transitions.Add((jobId, JobState.Scheduled, attempt, null));
                    break;
                case LeaseEnd.End end:
                    ended.Add(new EndedRow(jobId, (int)end.State, end.Cause));
                    transitions.Add((jobId, end.State, attempt, null));
                    break;
            }
        }

        await RecordTransitionsBatchAsync(connection, transaction, transitions, now, cancellationToken)
            .ConfigureAwait(false);

        // The transition log is written first, before either UPDATE takes an X lock on jobs. Its FK
        // to jobs makes SQL Server read every jobs row the insert names, and the optimizer serves that
        // read with a full scan of jobs whatever the batch size. A scan under READ COMMITTED takes an
        // S lock per row, and S is compatible with the U locks the READPAST select above holds, so
        // concurrent sweeps pass through each other. Writing it last instead puts the same scan behind
        // every other sweeper's X locks, and two sweeps then deadlock on jobs (§5.5).
        // Set-based disposition: one UPDATE does the whole retry set, one more does the ended set -
        // O(1) statements, not one per job. The sweep takes up to the group's MaxClaimBatch rows,
        // which nothing caps, so each set rides in as one JSON parameter and OPENJSON unpacks it: a
        // per-row parameter list passes the 2,100-parameter limit of one statement. Both put the
        // payload first and hint INNER LOOP JOIN so each seeks the clustered PK per row and locks only
        // its own jobs. See the note on the fenced outcome UPDATE above.
        if (retries.Count > 0)
        {
            await using var reschedule = Cmd(
                """
                UPDATE j SET state = 0, due_time = d.due, lease_owner = NULL, lease_expiry = NULL, retry_cause = 2
                FROM OPENJSON(@payload) WITH (job_id uniqueidentifier '$.JobId', due datetimeoffset '$.Due') d
                INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
                """,
                connection, transaction);
            reschedule.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(retries);
            await reschedule.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ended.Count > 0)
        {
            var payload = JsonSerializer.Serialize(ended);
            await using var end = Cmd(
                """
                UPDATE j SET state = d.state, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0,
                    terminal_at = @now, terminal_cause = d.cause
                FROM OPENJSON(@payload)
                    WITH (job_id uniqueidentifier '$.JobId', state int '$.State', cause nvarchar(max) '$.Cause') d
                INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
                """,
                connection, transaction);
            end.Parameters.AddWithValue("now", now);
            end.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
            await end.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);

            // Crash after the terminal write, before the latch cascade: rollback must leave the
            // parent leased and every child latch un-resolved (issue 0034, invariant I2).
            await FailpointAsync("lease-expiry", cancellationToken).ConfigureAwait(false);

            // Latch resolution touches only ended jobs that actually parent a Dependency - one
            // lookup for the whole set, then cascade just those (§5.6, I2). The common
            // no-children sweep adds zero per-job statements.
            var parents = new List<Guid>();
            await using (var withChildren = Cmd(
                """
                SELECT DISTINCT parent_id FROM backwave.job_parents
                WHERE parent_id IN (SELECT job_id FROM OPENJSON(@payload) WITH (job_id uniqueidentifier '$.JobId'))
                """,
                connection, transaction))
            {
                withChildren.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
                await using var reader = await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(reader.GetGuid(0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else (issue 0032)
            foreach (var parentId in parents)
            {
                var parentState = (JobState)ended.Find(e => e.JobId == parentId)!.State;
                await ResolveChildLatchesAsync(connection, transaction, parentId, parentState, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return expired.Count;
    }

    // The set-valued payload row for the sweep's retry UPDATE.
    private sealed record RetryRow(Guid JobId, DateTimeOffset Due);

    /// <inheritdoc/>
    public async ValueTask<int> RelinquishLeasesAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("relinquish_leases", JobsCollection);
        try
        {
            return await RetryOnDeadlockAsync(
                () => RelinquishLeasesUntracedAsync(workerId, now, disposition, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<int> RelinquishLeasesUntracedAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Fenced on the lease itself: only rows this worker still holds, still Leased, so a job that
        // already reported an outcome is never revived. FORCESEEK keeps the read on
        // ix_backwave_jobs_lease_owner: a plan compiled on a small table scans the clustered index and
        // waits for a U lock on every live Lease it passes, which is how a hand-back and a claim deadlock.
        var held = new List<(Guid JobId, int Attempt, bool CancelRequested)>();
        await using (var select = Cmd(
            """
            SELECT job_id, attempt, cancel_requested
            FROM backwave.jobs WITH (UPDLOCK, ROWLOCK, FORCESEEK)
            WHERE state = 2 AND lease_owner = @owner
            ORDER BY job_id
            """,
            connection, transaction))
        {
            select.Parameters.AddWithValue("owner", workerId);
            await using var reader = await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                held.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetBoolean(2)));
            }
        }

        if (held.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // The claim already counted the Attempt, so the hand-back leaves it alone: a clean stop
        // skips the backoff but not the ceiling, and ends the job Cancelled when a cancel is pending.
        //
        // Transition Log (§5.12): one entry per relinquished job for its resulting state, at its
        // unchanged Attempt, atomic with the state writes. Built in this same pass, because the
        // ceiling is the policy's answer and asking it twice for one job invites two answers.
        var ready = new List<Guid>();
        var ended = new List<EndedRow>();
        var transitions = new List<(Guid JobId, JobState State, int Attempt, string? FailureDetail)>(held.Count);
        foreach (var (jobId, attempt, cancelRequested) in held)
        {
            switch (LeaseEnd.Relinquish(attempt, cancelRequested, now, disposition))
            {
                case LeaseEnd.Retry:
                    ready.Add(jobId);
                    transitions.Add((jobId, JobState.Scheduled, attempt, null));
                    break;
                case LeaseEnd.End end:
                    ended.Add(new EndedRow(jobId, (int)end.State, end.Cause));
                    transitions.Add((jobId, end.State, attempt, null));
                    break;
            }
        }

        // The transitions go in before either UPDATE takes an X lock on jobs, for the reason the
        // expiry path documents above.
        await RecordTransitionsBatchAsync(connection, transaction, transitions, now, cancellationToken)
            .ConfigureAwait(false);

        // The held set is every job this worker still holds, and a worker's pool has no ceiling, so it
        // can pass the 2,100-parameter limit of one statement. Each set rides in as one JSON parameter
        // and OPENJSON unpacks it, as the expiry sweep and ReportOutcomes do. The two UPDATEs on jobs
        // use INNER LOOP JOIN to pin the seek per row: OPENJSON carries no cardinality, and left to
        // itself the optimizer scans backwave.jobs and locks every row it passes (§5.5).
        if (ready.Count > 0)
        {
            // Every relinquished job comes back due at the same instant, so the ready set needs no
            // per-row payload beyond the id.
            await using var restore = Cmd(
                """
                UPDATE j
                SET state = 0, due_time = @now, lease_owner = NULL, lease_expiry = NULL
                FROM OPENJSON(@ids) WITH (job_id uniqueidentifier '$') d
                INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
                """,
                connection, transaction);
            restore.Parameters.AddWithValue("now", now);
            restore.Parameters.Add("ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(ready);
            await restore.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ended.Count > 0)
        {
            var payload = JsonSerializer.Serialize(ended);
            await using var end = Cmd(
                """
                UPDATE j SET state = d.state, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0,
                    terminal_at = @now, terminal_cause = d.cause
                FROM OPENJSON(@payload)
                    WITH (job_id uniqueidentifier '$.JobId', state int '$.State', cause nvarchar(max) '$.Cause') d
                INNER LOOP JOIN backwave.jobs j ON j.job_id = d.job_id
                """,
                connection, transaction);
            end.Parameters.AddWithValue("now", now);
            end.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
            await end.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);

            // Crash after the terminal write, before the latch cascade: the hand-back opens the
            // same torn-write window the expiry sweep does, so it gets the same seam under its own
            // name (issue 0034, invariant I2).
            await FailpointAsync("lease-relinquish", cancellationToken).ConfigureAwait(false);

            // Latch resolution touches only ended jobs that actually parent a Dependency, exactly
            // as the expiry path does (§5.6, I2).
            var parents = new List<Guid>();
            await using (var withChildren = Cmd(
                """
                SELECT DISTINCT parent_id FROM backwave.job_parents
                WHERE parent_id IN (SELECT job_id FROM OPENJSON(@payload) WITH (job_id uniqueidentifier '$.JobId'))
                """,
                connection, transaction))
            {
                withChildren.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
                await using var reader = await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(reader.GetGuid(0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else (issue 0032)
            foreach (var parentId in parents)
            {
                var parentState = (JobState)ended.Find(e => e.JobId == parentId)!.State;
                await ResolveChildLatchesAsync(connection, transaction, parentId, parentState, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return held.Count;
    }

    // The set-valued payload row for the terminal UPDATE and parent lookup of the sweep and the hand-back.
    private sealed record EndedRow(Guid JobId, int State, string Cause);

    // ── §5.8 Cancel ─────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<CancelResult> CancelJobAsync(
        Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await CancelCoreAsync(connection, transaction, jobId, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<CancelResult> CancelCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid jobId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        int state, attempt;
        await using (var current = Cmd(
            "SELECT state, attempt FROM backwave.jobs WITH (UPDLOCK, ROWLOCK) WHERE job_id = @id", connection, transaction))
        {
            current.Parameters.AddWithValue("id", jobId);
            await using var reader = await current.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                return CancelResult.NotCancellable;
            }
            (state, attempt) = (reader.GetInt32(0), reader.GetInt32(1));
        }

        switch ((JobState)state)
        {
            case JobState.Scheduled or JobState.AwaitingParent:
                await using (var cancel = Cmd(
                    "UPDATE backwave.jobs SET state = 4, terminal_at = @now, terminal_cause = @actor WHERE job_id = @id",
                    connection, transaction))
                {
                    cancel.Parameters.AddWithValue("id", jobId);
                    cancel.Parameters.AddWithValue("now", now);
                    cancel.Parameters.AddWithValue("actor", actor);
                    await cancel.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                // Transition Log (§5.12): the immediate Cancelled state, atomic with the cancel.
                await RecordTransitionAsync(connection, transaction, jobId, JobState.Cancelled, attempt, now, cancellationToken)
                    .ConfigureAwait(false);
                await ResolveChildLatchesAsync(connection, transaction, jobId, JobState.Cancelled, now, cancellationToken)
                    .ConfigureAwait(false);
                await AppendAuditAsync(connection, transaction, actor, OperatorAction.Cancel, jobId.ToString(), now, cancellationToken)
                    .ConfigureAwait(false);
                return CancelResult.CancelledImmediately;

            case JobState.Leased:
                await using (var request = Cmd(
                    "UPDATE backwave.jobs SET cancel_requested = 1 WHERE job_id = @id", connection, transaction))
                {
                    request.Parameters.AddWithValue("id", jobId);
                    await request.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                await AppendAuditAsync(connection, transaction, actor, OperatorAction.Cancel, jobId.ToString(), now, cancellationToken)
                    .ConfigureAwait(false);
                return CancelResult.CancellationRequested;

            default:
                return CancelResult.NotCancellable;
        }
    }

    // ── §5.8 Operator Actions (Requeue, Pause/Resume, TriggerScheduleNow, audit) ──

    /// <inheritdoc/>
    public async ValueTask<RequeueResult> RequeueAsync(
        Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Only Dead-Lettered (5) or Quarantined (6) recover; the state guard rejects anything
        // else without effect (§5.8). Attempt resets to 0, due now (§3).
        await using var update = Cmd(
            """
            UPDATE backwave.jobs
            SET state = 0, attempt = 0, due_time = @now, lease_owner = NULL, lease_expiry = NULL,
                cancel_requested = 0, terminal_at = NULL, terminal_cause = NULL, retry_cause = NULL
            OUTPUT inserted.job_id
            WHERE job_id = @id AND state IN (5, 6)
            """,
            connection, transaction);
        update.Parameters.AddWithValue("id", jobId);
        update.Parameters.AddWithValue("now", now);
        if (await update.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequeueResult.NotRequeueable;
        }

        // Transition Log (§5.12): back to Scheduled at Attempt 0 (the requeue resets the budget, §3).
        await RecordTransitionAsync(connection, transaction, jobId, JobState.Scheduled, attempt: 0, now, cancellationToken)
            .ConfigureAwait(false);
        await AppendAuditAsync(connection, transaction, actor, OperatorAction.Requeue, jobId.ToString(), now, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return RequeueResult.Requeued;
    }

    /// <inheritdoc/>
    public async ValueTask<RescheduleResult> RescheduleAsync(
        Guid jobId, DateTimeOffset dueTime, string actor, DateTimeOffset now,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        return await InWriteTransactionAsync(
                transaction, "reschedule_write",
                async (connection, writing) =>
                    (await RescheduleCoreAsync(connection, writing, jobId, dueTime, actor, now, cancellationToken).ConfigureAwait(false), true),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<RescheduleResult> RescheduleCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid jobId, DateTimeOffset dueTime,
        string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Only a waiting job (Scheduled 0, AwaitingParent 1) moves; the state guard rejects anything
        // else without effect (§5.8). A claim's U lock on the row makes this wait, then see Leased.
        // One row by primary key and then the audit insert: no other job row, no transition. OUTPUT
        // hands back the due time the move replaces, for the audit detail.
        await using var update = Cmd(
            """
            UPDATE backwave.jobs SET due_time = @due
            OUTPUT deleted.due_time
            WHERE job_id = @id AND state IN (0, 1)
            """,
            connection, transaction);
        update.Parameters.AddWithValue("id", jobId);
        update.Parameters.AddWithValue("due", dueTime);
        if (await update.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not DateTimeOffset from)
        {
            return RescheduleResult.NotReschedulable;
        }

        // The state does not change, so no Transition Log entry (§5.12); the audit record is the
        // history. SQL Server has no Wake-Up Hint, so a job moved to now is seen at the next poll.
        await AppendAuditAsync(
                connection, transaction, actor, OperatorAction.Reschedule, jobId.ToString(), now,
                new RescheduleAuditDetail(from, dueTime), cancellationToken)
            .ConfigureAwait(false);
        return RescheduleResult.Rescheduled;
    }

    /// <inheritdoc/>
    public ValueTask PauseQueueAsync(
        string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => SetPausedAsync(queue, paused: true, actor, OperatorAction.PauseQueue, now, cancellationToken);

    /// <inheritdoc/>
    public ValueTask ResumeQueueAsync(
        string queue, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
        => SetPausedAsync(queue, paused: false, actor, OperatorAction.ResumeQueue, now, cancellationToken);

    private async ValueTask SetPausedAsync(
        string queue, bool paused, string actor, OperatorAction action, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // HOLDLOCK serializes concurrent first-upserts of the same Queue, as SetConcurrencyLimit does.
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Serialize against an in-flight claim's first-config read (issue 0193): take the same app lock
        // the claim read path takes, so this pause serializes with a claim even before any queue_limits
        // row exists (the UPDLOCK phantom lock alone does not reliably serialize). Released at commit.
        await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        await using (var upsert = Cmd(
            """
            IF EXISTS (SELECT 1 FROM backwave.queue_limits WITH (UPDLOCK, HOLDLOCK) WHERE queue = @queue)
                UPDATE backwave.queue_limits SET paused = @paused WHERE queue = @queue;
            ELSE
                INSERT INTO backwave.queue_limits (queue, paused) VALUES (@queue, @paused);
            """,
            connection, transaction))
        {
            upsert.Parameters.AddWithValue("queue", queue);
            upsert.Parameters.Add("paused", SqlDbType.Bit).Value = paused;
            await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await AppendAuditAsync(connection, transaction, actor, action, queue, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        InvalidateQueueConfig(); // pause/resume on this process is honored on the next claim (0170)
    }

    /// <inheritdoc/>
    public async ValueTask<TriggerScheduleResult> TriggerScheduleNowAsync(
        string scheduleId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        (string WireName, byte[] Payload, string Queue)? schedule = null;
        await using (var select = Cmd(
            "SELECT wire_name, payload, queue FROM backwave.schedules WHERE schedule_id = @id", connection, transaction))
        {
            select.Parameters.AddWithValue("id", scheduleId);
            await using var reader = await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                schedule = (reader.GetString(0), reader.GetFieldValue<byte[]>(1), reader.GetString(2));
            }
        }
        if (schedule is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TriggerScheduleResult.ScheduleNotFound;
        }

        // One instance due now; the Cursor is never touched, so future ticks are unaffected.
        // The id is deterministic per (schedule, instant), so a retried trigger collapses.
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.jobs (job_id, wire_name, payload, queue, state, due_time, schedule_id)
            SELECT @id, @wire, @payload, @queue, 0, @due, @scheduleId
            WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = @id)
            """,
            connection, transaction))
        {
            insert.Parameters.AddWithValue("id", JobIds.ForMintedTick(scheduleId, now));
            insert.Parameters.AddWithValue("wire", schedule.Value.WireName);
            insert.Parameters.Add("payload", SqlDbType.VarBinary, -1).Value = schedule.Value.Payload;
            insert.Parameters.AddWithValue("queue", schedule.Value.Queue);
            insert.Parameters.AddWithValue("due", now);
            insert.Parameters.AddWithValue("scheduleId", scheduleId);
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                // Transition Log (§5.12): the minted instance's first Scheduled state, at Attempt 0.
                await RecordTransitionAsync(connection, transaction, JobIds.ForMintedTick(scheduleId, now),
                    JobState.Scheduled, attempt: 0, now, cancellationToken).ConfigureAwait(false);
            }
        }
        await AppendAuditAsync(connection, transaction, actor, OperatorAction.TriggerScheduleNow, scheduleId, now, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TriggerScheduleResult.Triggered;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<OperatorAuditRecord>> ListAuditRecordsAsync(
        string target, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT actor, action, target, recorded_at, detail FROM backwave.operator_audit WHERE target = @target ORDER BY [sequence]",
            connection);
        command.Parameters.AddWithValue("target", target);

        var records = new List<OperatorAuditRecord>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var action = (OperatorAction)reader.GetInt32(1);
            records.Add(new OperatorAuditRecord(
                reader.GetString(0), action, reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3))
            {
                Detail = OperatorAuditDetailCodec.Decode(action, target, reader.IsDBNull(4) ? null : reader.GetString(4)),
            });
        }
        return records;
    }

    // Appends one Operator audit record (§5.8) inside the action's transaction.
    private Task AppendAuditAsync(
        SqlConnection connection, SqlTransaction transaction, string actor, OperatorAction action,
        string target, DateTimeOffset now, CancellationToken cancellationToken)
        => AppendAuditAsync(connection, transaction, actor, action, target, now, detail: null, cancellationToken);

    private async Task AppendAuditAsync(
        SqlConnection connection, SqlTransaction transaction, string actor, OperatorAction action,
        string target, DateTimeOffset now, OperatorAuditDetail? detail, CancellationToken cancellationToken)
    {
        await using var audit = Cmd(
            """
            INSERT INTO backwave.operator_audit (actor, action, target, recorded_at, detail)
            VALUES (@actor, @action, @target, @now, @detail)
            """,
            connection, transaction);
        audit.Parameters.AddWithValue("actor", actor);
        audit.Parameters.AddWithValue("action", (int)action);
        audit.Parameters.AddWithValue("target", target);
        audit.Parameters.Add("now", SqlDbType.DateTimeOffset).Value = now;
        audit.Parameters.Add("detail", SqlDbType.NVarChar, 450).Value =
            (object?)OperatorAuditDetailCodec.Encode(detail) ?? DBNull.Value;
        await audit.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // Appends one Transition Log entry (§5.12) for a job's resulting state, inside the SAME
    // transaction as the state change it records — a crash leaves neither or both (§4). The
    // ordinal is the per-job max + 1 (a sub-select against the same table), so it climbs even as
    // oldest rows age out. The trailing bounded delete enforces MaxTransitionsPerJob (§7): once the
    // cap is exceeded, the oldest entry is dropped, and it runs only when this entry put the cap in
    // play. `now` is always the caller's clock - the database clock is never consulted.
    // `failureDetail` is the Shell-captured exception text, written only on a failing transition
    // (§5.12) and clamped to MaxFailureDetailBytes; null on every other transition.
    private async Task RecordTransitionAsync(
        SqlConnection connection, SqlTransaction transaction, Guid jobId, JobState state,
        int attempt, DateTimeOffset now, CancellationToken cancellationToken, string? failureDetail = null)
    {
        // Job History Policy (§5.12, ADR 0011) gates writes, not schema. Off appends no row at all;
        // Transitions appends the row but never the detail; the full rung keeps the clamped detail.
        // The table always exists — flipping the policy is config, never a migration.
        if (_historyPolicy == JobHistoryPolicy.Off)
        {
            return;
        }
        if (_historyPolicy == JobHistoryPolicy.Transitions)
        {
            failureDetail = null; // record the transition, but never the detail it would have carried
        }

        // OUTPUT the assigned ordinal so the prune can be skipped entirely (below) when the entry
        // just written has not reached the cap - the common 2-transition job pays no DELETE round-trip.
        long ordinal;
        await using (var insert = Cmd(
            $"""
            {RegisterTransitionWriter}
            INSERT INTO backwave.job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail)
            OUTPUT inserted.ordinal
            SELECT @id, COALESCE(MAX(ordinal) + 1, 0), @now, @state, @attempt, @detail
            FROM backwave.job_transitions WHERE job_id = @id
            """,
            connection, transaction))
        {
            insert.Parameters.AddWithValue("id", jobId);
            insert.Parameters.Add("now", SqlDbType.DateTimeOffset).Value = now;
            insert.Parameters.AddWithValue("state", (int)state);
            insert.Parameters.AddWithValue("attempt", attempt);
            insert.Parameters.AddWithValue(
                "detail", (object?)options.Bounds.ClampFailureDetail(failureDetail) ?? DBNull.Value);
            ordinal = (long)(await insert.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        }

        // Per-job-life cap (§7): skip the prune entirely unless the entry just written reached the
        // cap - a job nowhere near MaxTransitionsPerJob never pays the DELETE. Under the cap the
        // delete could only be a no-op: its bound is MAX(ordinal) - cap, which is negative while the
        // newest ordinal is below the cap, and no ordinal is negative. When the entry did reach it,
        // the bounded DELETE keeps only the newest MaxTransitionsPerJob entries, dropping oldest.
        if (ordinal < options.Bounds.MaxTransitionsPerJob)
        {
            return;
        }
        await using var prune = Cmd(
            """
            DELETE FROM backwave.job_transitions
            WHERE job_id = @id AND ordinal <= (
                SELECT MAX(ordinal) FROM backwave.job_transitions WHERE job_id = @id
            ) - @cap
            """,
            connection, transaction);
        prune.Parameters.AddWithValue("id", jobId);
        prune.Parameters.AddWithValue("cap", options.Bounds.MaxTransitionsPerJob);
        await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // Appends a BATCH of Transition Log entries (§5.12) in ONE set-based INSERT — the per-row
    // recorder amortized for the claim, batched-report, and lease-sweep paths, where each job
    // appears exactly once per batch so its ordinal (the per-job MAX(ordinal)+1) is well-defined.
    // OPENJSON unpacks the payload into a set; the LEFT JOIN supplies each job's current
    // MAX(ordinal). Runs inside the caller's transaction, so the whole batch is atomic with the
    // lease/outcome write, exactly as the per-row calls were. The global Position rides the
    // job_transitions sequence default, one NEXT VALUE per row. One set-based DELETE prunes the
    // batch to MaxTransitionsPerJob (§7). Honors the history policy: Off writes nothing;
    // Transitions writes the rows but never the detail; the full rung keeps the clamped detail.
    // `now` is always the caller's clock.
    private async Task RecordTransitionsBatchAsync(
        SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<(Guid JobId, JobState State, int Attempt, string? FailureDetail)> rows,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rows.Count == 0 || _historyPolicy == JobHistoryPolicy.Off)
        {
            return;
        }

        var payloadRows = new TransitionRow[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            // Transitions records the row but never the detail; the full rung clamps and keeps it.
            var detail = _historyPolicy == JobHistoryPolicy.Transitions
                ? null
                : options.Bounds.ClampFailureDetail(rows[i].FailureDetail);
            payloadRows[i] = new TransitionRow(rows[i].JobId, (int)rows[i].State, rows[i].Attempt, detail);
        }
        var payload = JsonSerializer.Serialize(payloadRows);

        // OUTPUT the assigned ordinals so the prune can be skipped entirely (below) when no job in
        // the batch has reached the cap — the common 2-transition job pays no DELETE round-trip.
        long maxNewOrdinal;
        // Materialize the payload into a keyed table variable before the INSERT. OPENJSON carries no
        // cardinality, and the key lets the optimizer cost the join to job_transitions.
        // The key does not settle the FK check to jobs. That plan stays the optimizer's to pick, and
        // for a batch that is large next to the jobs table it picks a full scan, which asks for an S
        // lock on rows outside this batch. No hint removes that scan: LOOP JOIN only moves it into an
        // eager index spool. So the caller, not the plan, must make the scan safe. A caller that
        // records transitions while it holds only U locks passes through concurrent scans, because U
        // and S are compatible - see the note in ExpireLeasesUntracedAsync.
        await using (var insert = Cmd(
            $"""
            {DeclareTransitionBatch}
            INSERT INTO @batch (job_id, state, attempt, detail)
            SELECT job_id, state, attempt, detail
            FROM OPENJSON(@payload)
                WITH (job_id uniqueidentifier '$.JobId', state int '$.State',
                      attempt int '$.Attempt', detail nvarchar(max) '$.Detail');

            {InsertTransitionsFromBatch}
            """,
            connection, transaction))
        {
            insert.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
            insert.Parameters.Add("now", SqlDbType.DateTimeOffset).Value = now;
            await using var reader = await insert.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            maxNewOrdinal = await ReadMaxOrdinalAsync(reader, cancellationToken).ConfigureAwait(false);
        }

        await PruneTransitionsAsync(connection, transaction, maxNewOrdinal, () => payload, cancellationToken)
            .ConfigureAwait(false);
    }

    // READCOMMITTED reads the row version at any isolation level, so a caller's Transactional Enqueue
    // never blocks a report's write of the row.
    internal const string RegisterTransitionWriter =
        """
        DECLARE @bw_horizon_epoch smallint = (SELECT epoch FROM backwave.observer_log_horizon WITH (READCOMMITTED) WHERE id = 1), @bw_horizon_lock int;
        IF @bw_horizon_epoch IS NOT NULL
        BEGIN
            IF @@TRANCOUNT = 0
                THROW 51290, N'A Transition Log entry must be written inside a transaction, so that it registers on the Commit Horizon.', 1;
            IF @bw_horizon_epoch = 0
                EXEC @bw_horizon_lock = sp_getapplock @Resource = N'backwave.observer_log.0', @LockMode = 'Shared', @LockOwner = 'Transaction';
            ELSE
                EXEC @bw_horizon_lock = sp_getapplock @Resource = N'backwave.observer_log.1', @LockMode = 'Shared', @LockOwner = 'Transaction';
            IF @bw_horizon_lock < 0
                THROW 51290, N'sp_getapplock did not register this transaction on the Commit Horizon, so an Observer could pass its Transition Log entries.', 1;
        END
        """;

    // The keyed table variable the Transition Log INSERT reads its rows from.
    private const string DeclareTransitionBatch =
        "DECLARE @batch TABLE (job_id uniqueidentifier PRIMARY KEY, state int, attempt int, detail nvarchar(max));";

    // Appends one Transition Log entry per @batch row at the job's next ordinal and returns the
    // assigned ordinals. The batch recorder, the claim, and the report write through this one
    // statement. The caller declares @batch with at least the columns of DeclareTransitionBatch -
    // job_id (the key), state, attempt, and detail - and binds @now.
    private const string InsertTransitionsFromBatch =
        $"""
        {RegisterTransitionWriter}
        INSERT INTO backwave.job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail)
        OUTPUT inserted.ordinal
        SELECT d.job_id, COALESCE(t.maxord, -1) + 1, @now, d.state, d.attempt, d.detail
        FROM @batch d
        LEFT JOIN (
            SELECT job_id, MAX(ordinal) AS maxord
            FROM backwave.job_transitions
            WHERE job_id IN (SELECT job_id FROM @batch)
            GROUP BY job_id
        ) t ON t.job_id = d.job_id;
        """;

    // Reads the ordinals InsertTransitionsFromBatch returned and gives the highest, or -1 for none.
    private static async ValueTask<long> ReadMaxOrdinalAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        var maxNewOrdinal = -1L;
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var ordinal = reader.GetInt64(0);
            if (ordinal > maxNewOrdinal)
            {
                maxNewOrdinal = ordinal;
            }
        }
        return maxNewOrdinal;
    }

    // Per-job-life cap (§7) for a batch whose highest new ordinal is maxNewOrdinal. payload gives the
    // batch as a JSON array of rows with a JobId, and only a prune that runs asks for it.
    private async Task PruneTransitionsAsync(
        SqlConnection connection, SqlTransaction transaction, long maxNewOrdinal, Func<string> payload,
        CancellationToken cancellationToken)
    {
        // Skip the prune entirely unless some job's new ordinal reached the cap — a job nowhere near
        // MaxTransitionsPerJob never pays the DELETE. When some job did reach it, one set-based DELETE
        // keeps only the newest MaxTransitionsPerJob per job (the correlated MAX no-ops for the jobs
        // still under the cap).
        if (maxNewOrdinal < options.Bounds.MaxTransitionsPerJob)
        {
            return;
        }
        await using var prune = Cmd(
            """
            DELETE jt FROM backwave.job_transitions AS jt
            WHERE jt.job_id IN (SELECT job_id FROM OPENJSON(@payload)
                                WITH (job_id uniqueidentifier '$.JobId'))
              AND jt.ordinal <= (SELECT MAX(ordinal) FROM backwave.job_transitions x WHERE x.job_id = jt.job_id) - @cap
            """,
            connection, transaction);
        prune.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload();
        prune.Parameters.AddWithValue("cap", options.Bounds.MaxTransitionsPerJob);
        await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The set-valued transition row for the batch INSERT, serialized to JSON and unpacked by OPENJSON.
    // Property names are the OPENJSON '$.X' paths above; the CLR types map to the WITH column types.
    private sealed record TransitionRow(Guid JobId, int State, int Attempt, string? Detail);

    // ── §5.7 Schedules & minting ────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask UpsertScheduleAsync(ScheduleRecord schedule, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Redefining a schedule keeps its Cursor: ticks already resolved never replay.
        // HOLDLOCK serializes concurrent upserts of the same new schedule id — but only
        // inside a transaction; in autocommit the range lock releases per statement and
        // two first-upserts race straight into a PK violation.
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            IF EXISTS (SELECT 1 FROM backwave.schedules WITH (UPDLOCK, HOLDLOCK) WHERE schedule_id = @id)
                UPDATE backwave.schedules
                SET cron = @cron, wire_name = @wire, payload = @payload, queue = @queue,
                    time_zone_id = @zone, catch_up = @catchUp, no_overlap = @noOverlap
                WHERE schedule_id = @id;
            ELSE
                INSERT INTO backwave.schedules
                    (schedule_id, cron, wire_name, payload, queue, [cursor], time_zone_id, catch_up, no_overlap)
                VALUES (@id, @cron, @wire, @payload, @queue, @cursor, @zone, @catchUp, @noOverlap);
            """,
            connection, transaction);
        command.Parameters.AddWithValue("id", schedule.ScheduleId);
        command.Parameters.AddWithValue("cron", schedule.Cron);
        command.Parameters.AddWithValue("wire", schedule.WireName);
        command.Parameters.Add("payload", SqlDbType.VarBinary, -1).Value = schedule.Payload.ToArray();
        command.Parameters.AddWithValue("queue", schedule.Queue);
        command.Parameters.AddWithValue("cursor", schedule.Cursor);
        command.Parameters.Add("zone", SqlDbType.NVarChar, 450).Value = (object?)schedule.TimeZoneId ?? DBNull.Value;
        command.Parameters.AddWithValue("catchUp", (int)schedule.CatchUp);
        command.Parameters.AddWithValue("noOverlap", schedule.NoOverlap);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RemoveScheduleAsync(string scheduleId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "DELETE FROM backwave.schedules WHERE schedule_id = @id", connection);
        command.Parameters.AddWithValue("id", scheduleId);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ScheduleSnapshot>> ListSchedulesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Payload is deliberately omitted from this hot-path listing (§5.7, issue 0039): the
        // mint planner never reads it, and MintDue re-reads it from the row, so the per-poll
        // load carries no blobs.
        await using var command = Cmd(
            """
            SELECT s.schedule_id, s.cron, s.wire_name, s.queue, s.[cursor],
                   s.time_zone_id, s.catch_up, s.no_overlap, s.skipped_ticks,
                   CASE WHEN EXISTS (SELECT 1 FROM backwave.jobs j
                                     WHERE j.schedule_id = s.schedule_id AND j.state IN (0, 1, 2))
                        THEN 1 ELSE 0 END AS has_live
            FROM backwave.schedules s
            ORDER BY s.schedule_id
            """,
            connection);

        var snapshots = new List<ScheduleSnapshot>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            snapshots.Add(new ScheduleSnapshot(
                new ScheduleRecord
                {
                    ScheduleId = reader.GetString(0),
                    Cron = reader.GetString(1),
                    WireName = reader.GetString(2),
                    Payload = ReadOnlyMemory<byte>.Empty,
                    Queue = reader.GetString(3),
                    Cursor = reader.GetFieldValue<DateTimeOffset>(4),
                    TimeZoneId = reader.IsDBNull(5) ? null : reader.GetString(5),
                    CatchUp = (CatchUpPolicy)reader.GetInt32(6),
                    NoOverlap = reader.GetBoolean(7),
                    SkippedTicks = ParseSkippedTicks(reader.GetString(8)),
                },
                HasLiveInstance: reader.GetInt32(9) == 1));
        }
        return snapshots;
    }

    /// <inheritdoc/>
    public async ValueTask<int> MintDueAsync(
        IReadOnlyList<MintDecision> decisions, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var minted = 0;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        foreach (var decision in decisions)
        {
            await using var transaction = (SqlTransaction)await connection
                .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Cursor fencing: advancing the cursor claims the decision's ticks whole.
            (string WireName, byte[] Payload, string Queue, string SkippedTicks)? schedule = null;
            await using (var fence = Cmd(
                """
                UPDATE backwave.schedules
                SET [cursor] = @newCursor
                OUTPUT inserted.wire_name, inserted.payload, inserted.queue, inserted.skipped_ticks
                WHERE schedule_id = @id AND [cursor] = @expected
                """,
                connection, transaction))
            {
                fence.Parameters.AddWithValue("id", decision.ScheduleId);
                fence.Parameters.AddWithValue("expected", decision.ExpectedCursor);
                fence.Parameters.AddWithValue("newCursor", decision.NewCursor);
                await using var reader = await fence.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    schedule = (reader.GetString(0), reader.GetFieldValue<byte[]>(1),
                        reader.GetString(2), reader.GetString(3));
                }
            }
            if (schedule is null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue; // another node already minted these ticks
            }

            if (decision.SkippedTicks.Count > 0)
            {
                var combined = ParseSkippedTicks(schedule.Value.SkippedTicks)
                    .Concat(decision.SkippedTicks)
                    .TakeLast(options.Bounds.MaxRecordedSkippedTicks)
                    .ToList();
                await using var record = Cmd(
                    "UPDATE backwave.schedules SET skipped_ticks = @ticks WHERE schedule_id = @id",
                    connection, transaction);
                record.Parameters.AddWithValue("id", decision.ScheduleId);
                record.Parameters.AddWithValue("ticks", RenderSkippedTicks(combined));
                await record.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }

            // Crash after the cursor advanced, before the instances are minted: rollback must
            // restore the cursor so the ticks are minted, never silently lost (issue 0034).
            await FailpointAsync("mint-due", cancellationToken).ConfigureAwait(false);

            foreach (var tick in decision.Ticks)
            {
                await using var insert = Cmd(
                    """
                    INSERT INTO backwave.jobs (job_id, wire_name, payload, queue, state, due_time, schedule_id)
                    SELECT @id, @wire, @payload, @queue, 0, @due, @scheduleId
                    WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = @id)
                    """,
                    connection, transaction);
                insert.Parameters.AddWithValue("id", JobIds.ForMintedTick(decision.ScheduleId, tick));
                insert.Parameters.AddWithValue("wire", schedule.Value.WireName);
                insert.Parameters.Add("payload", SqlDbType.VarBinary, -1).Value = schedule.Value.Payload;
                insert.Parameters.AddWithValue("queue", schedule.Value.Queue);
                insert.Parameters.AddWithValue("due", tick);
                insert.Parameters.AddWithValue("scheduleId", decision.ScheduleId);
                if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) > 0)
                {
                    minted++;
                    // MintDue carries no `now`; the tick (the instance's due instant) is the
                    // deterministic timestamp for its first Scheduled transition (§5.12).
                    await RecordTransitionAsync(connection, transaction, JobIds.ForMintedTick(decision.ScheduleId, tick),
                        JobState.Scheduled, attempt: 0, tick, cancellationToken).ConfigureAwait(false);
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return minted;
    }

    // ── §5.10 Queue configuration ───────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask SetConcurrencyLimitAsync(
        string queue, int? limit, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // The transaction holds the HOLDLOCK range until commit, serializing concurrent
        // first-upserts of the same Queue (autocommit would release it per statement).
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Serialize against an in-flight claim's first-config read (issue 0193): take the same app lock
        // the claim read path takes, so this first-ever limit serializes with a claim even before any
        // queue_limits row exists (the UPDLOCK phantom lock alone does not reliably serialize).
        await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        await using (var command = Cmd(
            """
            IF EXISTS (SELECT 1 FROM backwave.queue_limits WITH (UPDLOCK, HOLDLOCK) WHERE queue = @queue)
                UPDATE backwave.queue_limits SET max_concurrent = @limit WHERE queue = @queue;
            ELSE
                INSERT INTO backwave.queue_limits (queue, max_concurrent) VALUES (@queue, @limit);
            """,
            connection, transaction))
        {
            command.Parameters.AddWithValue("queue", queue);
            command.Parameters.Add("limit", SqlDbType.Int).Value = (object?)limit ?? DBNull.Value;
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await AppendAuditAsync(
            connection, transaction, actor, OperatorAction.SetConcurrencyLimit, queue, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        InvalidateQueueConfig(); // a limit set/cleared on this process is honored on the next claim (0170)
    }

    // ── §5.9 Monitor reads ──────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            $"SELECT {JobColumns} FROM backwave.jobs WHERE job_id = @id", connection);
        command.Parameters.AddWithValue("id", jobId);
        JobRecord? record;
        await using (var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            record = await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
        }
        if (record is null)
        {
            return null;
        }
        var tags = await HydrateTagsAsync(connection, [record.JobId], cancellationToken).ConfigureAwait(false);
        return record with { Tags = tags.TryGetValue(record.JobId, out var set) ? set : JobTags.Empty };
    }

    /// <inheritdoc/>
    public async ValueTask<ReadOnlyMemory<byte>?> GetJobOutputAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Reads ONLY the output column (ADR 0026), so a large blob never rides the listing/claim
        // path. Null for an unknown job or one that never set output; deleted with the job row under
        // retention for free. The Core never calls this — no determinism-boundary surface.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT output FROM backwave.jobs WHERE job_id = @id", connection);
        command.Parameters.Add("id", SqlDbType.UniqueIdentifier).Value = jobId;
        var result = await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
        // Explicit nullable cast: byte[] has an implicit conversion to ReadOnlyMemory<byte>, so an
        // unqualified `: null` here would be the empty `default` memory (HasValue) rather than no value.
        return result is byte[] bytes ? new ReadOnlyMemory<byte>(bytes) : (ReadOnlyMemory<byte>?)null;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobTransition>> GetJobHistoryAsync(
        Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The Transition Log, oldest first (§5.12). Rows are deleted with the job via FK cascade
        // (§5.11), so an absent or purged job simply yields an empty timeline.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT ordinal, recorded_at, state, attempt, failure_detail
            FROM backwave.job_transitions WHERE job_id = @id ORDER BY ordinal
            """,
            connection);
        command.Parameters.AddWithValue("id", jobId);

        var transitions = new List<JobTransition>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            transitions.Add(new JobTransition(
                reader.GetInt64(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                ReadState(reader, 2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return transitions;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobRecord>> ListJobsAsync(
        JobQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Only the filters a query actually uses become predicates: the catch-all
        // (@x IS NULL OR col = @x) form defeats index seeks on both databases (§5.9).
        await using var command = new SqlCommand { Connection = connection };
        var conditions = new List<string>();
        AppendScopeConditions(query, conditions, command);
        var newestFirst = query.SortDirection == JobSortDirection.NewestFirst;
        if (query.AfterSequence is { } after)
        {
            // The cursor is direction-relative: newest-first continues toward OLDER jobs.
            conditions.Add(newestFirst ? "[sequence] < @after" : "[sequence] > @after");
            command.Parameters.Add("after", SqlDbType.BigInt).Value = after;
        }
        var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
        var order = newestFirst ? "ORDER BY [sequence] DESC" : "ORDER BY [sequence]";
        command.CommandText = _schema.Rewrite($"SELECT TOP (@take) {JobColumns} FROM backwave.jobs {where} {order}");
        command.Parameters.AddWithValue("take", Math.Min(query.MaxResults, options.Bounds.MaxMonitorPageSize));

        var jobs = new List<JobRecord>();
        await using (var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                jobs.Add(ReadJob(reader));
            }
        }
        return await WithTagsAsync(connection, jobs, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<QueueStateCount>> CountJobsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT queue, state, count(*) FROM backwave.jobs GROUP BY queue, state ORDER BY queue, state",
            connection);

        var counts = new List<QueueStateCount>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            counts.Add(new QueueStateCount(
                reader.GetString(0), ReadState(reader, 1), reader.GetInt32(2)));
        }
        return counts;
    }

    /// <inheritdoc/>
    public async ValueTask<long> CountMatchingJobsAsync(JobQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand { Connection = connection };
        var conditions = new List<string>();
        AppendScopeConditions(query, conditions, command);
        var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
        command.CommandText = _schema.Rewrite($"SELECT COUNT_BIG(*) FROM backwave.jobs {where}");
        return (long)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // Builds the §5.9 scope conditions shared by the job list, count, and facet reads — the scalar filters
    // plus the AND-ed tag predicates (ADR 0022), each an EXISTS over job_tags correlated to the job
    // row (has-key-any-value omits the value condition). Everything is parameterized onto `command`.
    // Pagination is NOT a scope condition — the caller adds it. The empty-string key sentinel carries
    // Labels; [key]/[value] are bracketed reserved words.
    private static void AppendScopeConditions(JobQuery query, List<string> conditions, SqlCommand command)
    {
        if (query.State is { } state)
        {
            conditions.Add("state = @state");
            command.Parameters.Add("state", SqlDbType.Int).Value = (int)state;
        }
        if (query.Queue is { } queue)
        {
            conditions.Add("queue = @queue");
            command.Parameters.Add("queue", SqlDbType.NVarChar, 450).Value = queue;
        }
        if (query.WireName is { } wire)
        {
            conditions.Add("wire_name = @wire");
            command.Parameters.Add("wire", SqlDbType.NVarChar, 450).Value = wire;
        }
        if (query.ScheduleId is { } scheduleId)
        {
            conditions.Add("schedule_id = @scheduleId");
            command.Parameters.Add("scheduleId", SqlDbType.NVarChar, 450).Value = scheduleId;
        }
        if (query.Retrying)
        {
            conditions.Add("state = 0 AND retry_cause IS NOT NULL");
        }
        for (var i = 0; i < query.TagPredicates.Count; i++)
        {
            var predicate = query.TagPredicates[i];
            var keyParam = $"tagKey{i}";
            if (predicate.Value is { } value)
            {
                var valueParam = $"tagValue{i}";
                conditions.Add(
                    $"EXISTS (SELECT 1 FROM backwave.job_tags t WHERE t.job_id = jobs.job_id "
                    + $"AND t.[key] = @{keyParam} AND t.[value] = @{valueParam})");
                command.Parameters.Add(keyParam, SqlDbType.NVarChar, 200).Value = predicate.Key;
                command.Parameters.Add(valueParam, SqlDbType.NVarChar, 200).Value = value;
            }
            else
            {
                conditions.Add(
                    $"EXISTS (SELECT 1 FROM backwave.job_tags t WHERE t.job_id = jobs.job_id AND t.[key] = @{keyParam})");
                command.Parameters.Add(keyParam, SqlDbType.NVarChar, 200).Value = predicate.Key;
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<TagFacet>> FacetAsync(
        string key, JobQuery? baseQuery = null, int maxResults = int.MaxValue, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand { Connection = connection };
        command.Parameters.Add("key", SqlDbType.NVarChar, 200).Value = key;
        command.Parameters.Add("max", SqlDbType.Int).Value = Math.Max(0, maxResults);

        // COUNT(DISTINCT job_id) is distinct-JOB counting (ADR 0022), so a job carrying the same Tag
        // once is never double-counted; a multi-value key counts the job under each value. The
        // unscoped case is served by the ([key], [value]) index; a baseQuery scopes the population
        // FIRST with the same predicates ListJobs uses, as an `IN (<scoped job ids>)` subquery. ORDER
        // BY count DESC, [value] ASC under Latin1_General_BIN2 — the byte-ordinal In-Memory tiebreak —
        // then TOP (@max) keeps the top buckets (ADR 0042); TOP (0) yields no rows. The explicit binary
        // collation matters now the cap decides membership: under the database's default (typically
        // case-insensitive) collation two buckets tied on count could rank the other way, so the cap
        // would keep a different bucket than the reference store and the other adapters. [key]/[value]
        // are bracketed reserved words.
        var scope = string.Empty;
        if (baseQuery is not null)
        {
            var conditions = new List<string>();
            AppendScopeConditions(baseQuery, conditions, command);
            var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
            scope = $"AND job_id IN (SELECT job_id FROM backwave.jobs {where})";
        }
        command.CommandText = _schema.Rewrite(
            $"SELECT TOP (@max) [value], count(DISTINCT job_id) FROM backwave.job_tags WHERE [key] = @key {scope} "
            + "GROUP BY [value] ORDER BY count(DISTINCT job_id) DESC, [value] COLLATE Latin1_General_BIN2");

        var facets = new List<TagFacet>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            facets.Add(new TagFacet(reader.GetString(0), reader.GetInt32(1)));
        }
        return facets;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<TagSuggestion>> SuggestTagsAsync(
        TagSuggestQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var limit = Math.Clamp(query.MaxResults, 1, TagSuggestQuery.MaxSuggestResults);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand { Connection = connection };
        command.Parameters.Add("limit", SqlDbType.Int).Value = limit;
        // The prefix is escaped for LIKE (\, %, _) and folded by LOWER(); Latin1_General_BIN2 makes both
        // the fold match and the ordering byte-ordinal, so the ASCII-CI + lexicographic promises hold
        // identically to the reference store even on a case-insensitive database. The v9 persisted
        // key_lower/value_lower columns (and their index) materialize the fold. SQL Server has no row-
        // value comparison, so each keyset `>` is expanded to the lead-strict-or-equal-then-next form.
        command.Parameters.Add("prefix", SqlDbType.NVarChar, 400).Value = EscapeLike(query.Prefix);

        var suggestions = new List<TagSuggestion>();
        if (query.Key is not null)
        {
            // Stage two: distinct values under one key (key="" ⇒ Labels), keyset-paged by value.
            command.Parameters.Add("key", SqlDbType.NVarChar, 200).Value = query.Key;
            var cursor = string.Empty;
            if (query.After is { } after)
            {
                command.Parameters.Add("av", SqlDbType.NVarChar, 200).Value = after.Value;
                cursor = "AND (value_lower COLLATE Latin1_General_BIN2 > LOWER(@av) COLLATE Latin1_General_BIN2 "
                    + "OR (value_lower COLLATE Latin1_General_BIN2 = LOWER(@av) COLLATE Latin1_General_BIN2 "
                    + "AND [value] COLLATE Latin1_General_BIN2 > @av COLLATE Latin1_General_BIN2)) ";
            }
            // Distinct values, folded/ordered byte-ordinally. The distinct is taken with an explicit
            // binary collation INSIDE the derived table so two values differing only in case (ACME vs
            // Acme) stay separate rows — SQL Server's default case-insensitive collation would collapse
            // them under a bare DISTINCT/GROUP BY. The outer ORDER BY then folds with LOWER() (mirrors
            // the reference store's DISTINCT-then-order shape without any GROUP-BY collation ambiguity).
            command.CommandText = _schema.Rewrite(
                "SELECT TOP (@limit) v FROM ("
                + "SELECT DISTINCT [value] COLLATE Latin1_General_BIN2 AS v FROM backwave.job_tags "
                + "WHERE [key] = @key AND value_lower COLLATE Latin1_General_BIN2 "
                + "LIKE LOWER(@prefix) COLLATE Latin1_General_BIN2 + '%' ESCAPE '\\' "
                + cursor
                + ") d "
                + "ORDER BY LOWER(v) COLLATE Latin1_General_BIN2, v COLLATE Latin1_General_BIN2");

            await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                suggestions.Add(new TagSuggestion(query.Key, reader.GetString(0)));
            }
            return suggestions;
        }

        // Stage one: Labels (section 0) then keys (section 1), one keyset order across both blocks.
        // The fold-prefix predicate is pushed INTO each DISTINCT subquery, on the persisted key_lower/
        // value_lower columns — the leading columns of the v9 index over them — so each branch is a
        // bounded range seek over the typed prefix, not a full scan-and-aggregate of every keyed/
        // labelled tag row that the outer filter would then prune. The outer clause carries only the
        // keyset cursor.
        var stageOneCursor = string.Empty;
        if (query.After is { } cursorItem)
        {
            var section = cursorItem.IsLabel ? 0 : 1;
            var name = cursorItem.IsLabel ? cursorItem.Value : cursorItem.Key;
            command.Parameters.Add("sec", SqlDbType.Int).Value = section;
            command.Parameters.Add("an", SqlDbType.NVarChar, 200).Value = name;
            // (section, lower(name), name) > (@sec, lower(@an), @an), expanded to nested strict-or-equal.
            stageOneCursor = "WHERE (section > @sec OR (section = @sec AND ("
                + "LOWER(name) COLLATE Latin1_General_BIN2 > LOWER(@an) COLLATE Latin1_General_BIN2 "
                + "OR (LOWER(name) COLLATE Latin1_General_BIN2 = LOWER(@an) COLLATE Latin1_General_BIN2 "
                + "AND name COLLATE Latin1_General_BIN2 > @an COLLATE Latin1_General_BIN2)))) ";
        }
        command.CommandText = _schema.Rewrite(
            "WITH tokens AS ("
            + "SELECT 0 AS section, name FROM (SELECT DISTINCT [value] COLLATE Latin1_General_BIN2 AS name FROM backwave.job_tags "
            + "WHERE key_lower = '' AND value_lower LIKE LOWER(@prefix) COLLATE Latin1_General_BIN2 + '%' ESCAPE '\\') l "
            + "UNION ALL "
            + "SELECT 1 AS section, name FROM (SELECT DISTINCT [key] COLLATE Latin1_General_BIN2 AS name FROM backwave.job_tags "
            + "WHERE key_lower <> '' AND key_lower LIKE LOWER(@prefix) COLLATE Latin1_General_BIN2 + '%' ESCAPE '\\') k) "
            + "SELECT TOP (@limit) section, name FROM tokens "
            + stageOneCursor
            + "ORDER BY section, LOWER(name) COLLATE Latin1_General_BIN2, name COLLATE Latin1_General_BIN2");

        await using var stageOneReader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await stageOneReader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = stageOneReader.GetString(1);
            suggestions.Add(stageOneReader.GetInt32(0) == 0
                ? new TagSuggestion(string.Empty, name)
                : new TagSuggestion(name, string.Empty));
        }
        return suggestions;
    }

    // Escape the LIKE metacharacters (backslash first, then % and _) so a typed prefix is matched
    // literally; the caller appends the '%' wildcard and uses ESCAPE '\'. T-SQL LIKE also treats '['
    // as a character-class opener (Postgres/SQLite do not), so a bracketed prefix like "[env]" would
    // otherwise match a character class instead of the literal text — escape it too. A lone ']' is
    // already literal in T-SQL, so it needs no escape.
    private static string EscapeLike(string prefix)
        => prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<QueueSettings>> ListQueueSettingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The Pause flag (§5.8) and Concurrency Limit (§5.10) share the one queue_limits row the
        // claim path already reads, so the operational settings read is a single scan of it.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT queue, paused, max_concurrent FROM backwave.queue_limits ORDER BY queue", connection);

        var settings = new List<QueueSettings>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            settings.Add(new QueueSettings(
                reader.GetString(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetInt32(2)));
        }
        return settings;
    }

    // ── Workflows (ADR 0023, issue 0120) ─────────────────────────────────────────
    //
    // The full Networked-Adapter surface, byte-for-byte equivalent to the In-Memory reference
    // (InMemoryJobStore.EnqueueWorkflowAsync/ValidateWorkflowLocked/ApplyWorkflowLocked). The whole
    // graph commits in ONE transaction — all-or-nothing — and under Transactional Enqueue it rides
    // the CALLER's transaction, so the co-resident whole-Workflow guarantee falls out: the graph
    // commits with their business write and rolls back with it (the outbox eliminated, ADR 0023).

    /// <inheritdoc/>
    public async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
        WorkflowDefinition workflow, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        workflow = workflow.WithDistinctParents();

        return await InWriteTransactionAsync(
                transaction, "workflow_write",
                async (connection, writing) =>
                {
                    var result = await EnqueueWorkflowCoreAsync(connection, writing, workflow, now, cancellationToken)
                        .ConfigureAwait(false);
                    return (result, result == WorkflowEnqueueResult.Ok);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowCoreAsync(
        SqlConnection connection, SqlTransaction transaction, WorkflowDefinition workflow,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // §5.1 / ADR 0023 admission rules for the whole graph, validated BEFORE any insert — a single
        // bad member rejects the whole batch and (because every write is in this transaction) leaves
        // the store untouched. Containment: a member's gating parent must be a member of THIS
        // Workflow (a new member, or — on append — an already-existing one).
        if (workflow.Members.Count == 0)
        {
            return WorkflowEnqueueResult.EmptyWorkflow;
        }

        if (workflow.IsAppend)
        {
            var target = await LockAppendTargetAsync(connection, transaction, workflow.WorkflowId, cancellationToken)
                .ConfigureAwait(false);
            if (target != WorkflowEnqueueResult.Ok)
            {
                return target;
            }
        }
        else if (await WorkflowExistsAsync(connection, transaction, workflow.WorkflowId, cancellationToken).ConfigureAwait(false))
        {
            return WorkflowEnqueueResult.DuplicateWorkflow;
        }

        var newMemberIds = new HashSet<Guid>();
        foreach (var member in workflow.Members)
        {
            if (!newMemberIds.Add(member.JobId))
            {
                return WorkflowEnqueueResult.DuplicateMember; // the same JobId twice in one batch
            }
        }
        // Allowed parents: new members ∪ (on append) the existing members of this Workflow that the batch names.
        var allowedParents = new HashSet<Guid>(newMemberIds);
        if (workflow.IsAppend)
        {
            var namedOutsideBatch = workflow.Members.SelectMany(m => m.Parents).Where(p => !newMemberIds.Contains(p))
                .Distinct().ToList();
            allowedParents.UnionWith(
                await ExistingMembersAsync(connection, transaction, workflow.WorkflowId, namedOutsideBatch, cancellationToken)
                    .ConfigureAwait(false));
        }

        foreach (var member in workflow.Members)
        {
            if (await JobExistsAsync(connection, transaction, member.JobId, cancellationToken).ConfigureAwait(false))
            {
                return WorkflowEnqueueResult.DuplicateMember;
            }
            if (member.Payload.Length > options.Bounds.MaxPayloadBytes)
            {
                return WorkflowEnqueueResult.PayloadTooLarge;
            }
            if (member.WireName.Length > options.Bounds.MaxWireNameLength)
            {
                return WorkflowEnqueueResult.WireNameTooLong;
            }
            if (options.Bounds.FindOverLengthTag(member.Tags) is not null)
            {
                return WorkflowEnqueueResult.TagTooLong;
            }
            if (member.Parents.Count > options.Bounds.MaxParentsPerJob)
            {
                return WorkflowEnqueueResult.TooManyParents;
            }
            if (member.Parents.Any(p => !allowedParents.Contains(p)))
            {
                return WorkflowEnqueueResult.ContainmentViolation;
            }
        }

        // The existence check above is an unlocked read, so two concurrent creates of the same id can
        // both pass it (neither insert is committed yet) and then race the writes below (issue 0194).
        // The primary keys are the arbiter — the 2627/2601 catch on the row here, a Duplicate from each
        // member insert — so the loser gets a defined result, never a raw PK violation. This failpoint
        // parks a create PAST every check so a test can pin that race deterministically; a no-op in production.
        await FailpointAsync("workflow-apply", cancellationToken).ConfigureAwait(false);

        // Apply. Append leaves the existing Workflows row untouched (its CreatedAt/name/lineage stand);
        // only a creation writes the row.
        if (!workflow.IsAppend)
        {
            await using var insertRow = Cmd(
                """
                INSERT INTO backwave.workflows (workflow_id, name, created_at, retention, restarted_from)
                VALUES (@id, @name, @createdAt, @retention, @restartedFrom)
                """,
                connection, transaction);
            insertRow.Parameters.AddWithValue("id", workflow.WorkflowId);
            insertRow.Parameters.Add("name", SqlDbType.NVarChar, -1).Value = (object?)workflow.Name ?? DBNull.Value;
            insertRow.Parameters.AddWithValue("createdAt", now);
            insertRow.Parameters.AddWithValue("retention", (int)workflow.Retention);
            insertRow.Parameters.Add("restartedFrom", SqlDbType.UniqueIdentifier).Value =
                (object?)workflow.RestartedFrom ?? DBNull.Value;
            try
            {
                await insertRow.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException exception) when (exception.Number is 2627 or 2601)
            {
                // A concurrent create won this id first (mirrors the jobs-insert catch in EnqueueCoreAsync).
                // Nothing else is written yet, so the whole graph rolls back and the caller gets the
                // defined duplicate result, not a thrown 2627.
                return WorkflowEnqueueResult.DuplicateWorkflow;
            }
        }

        // Members in dependency order (parents before children — possible because the builder
        // guarantees acyclicity), each stamped with the WorkflowId. EnqueueCoreAsync re-runs the §5.1
        // insert path so already-terminal in-workflow parents resolve the latch identically (the
        // ordering makes that a no-op here — parents are still live when their children insert).
        foreach (var member in TopologicallyOrdered(workflow.Members))
        {
            var applied = await EnqueueCoreAsync(connection, transaction, member, now, cancellationToken, workflow.WorkflowId)
                .ConfigureAwait(false);
            // A concurrent create can insert a member with the same JobId after this batch's existence
            // check passed (issue 0194); the member insert's NOT EXISTS guard / 2627 catch reports it as
            // Duplicate. Map it to the defined result — the graph rolls back whole — rather than re-throwing.
            if (applied == EnqueueResult.Duplicate)
            {
                return WorkflowEnqueueResult.DuplicateMember;
            }
            if (applied != EnqueueResult.Ok) // always-on assertion: everything else validated above
            {
                throw Invariant.Halt(
                    InvariantTrigger.WorkflowMemberEnqueueRejected,
                    $"Workflow enqueue rejected member {member.JobId} with {applied} inside the transaction that had already validated it.");
            }
        }

        // Structural edges (ADR 0023): immutable, recorded once, so the graph view stays total even
        // after the live gating edges (job_parents) resolve away. Append adds its new edges to the set.
        foreach (var member in workflow.Members)
        {
            foreach (var parent in member.Parents)
            {
                await using var edge = Cmd(
                    """
                    INSERT INTO backwave.workflow_edges (workflow_id, parent_id, child_id)
                    SELECT @workflowId, @parent, @child
                    WHERE NOT EXISTS (
                        SELECT 1 FROM backwave.workflow_edges
                        WHERE workflow_id = @workflowId AND parent_id = @parent AND child_id = @child)
                    """,
                    connection, transaction);
                edge.Parameters.AddWithValue("workflowId", workflow.WorkflowId);
                edge.Parameters.AddWithValue("parent", parent);
                edge.Parameters.AddWithValue("child", member.JobId);
                try
                {
                    await edge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqlException exception) when (exception.Number is 2627 or 2601)
                {
                    // Structural edges are immutable and recorded once, so a duplicate is a no-op — but
                    // the unlocked NOT EXISTS does not serialize two concurrent same-workflow appends of
                    // the same edge; the loser hits the primary key. Swallow it so the edge converges
                    // idempotently, matching Postgres's ON CONFLICT DO NOTHING (issue 0195).
                }
            }
        }

        return WorkflowEnqueueResult.Ok;
    }

    // REPEATABLEREAD holds the shared lock until the append commits, also under READ_COMMITTED_SNAPSHOT, so
    // it orders the append against a cancel mark.
    private async ValueTask<WorkflowEnqueueResult> LockAppendTargetAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT cancelled_at FROM backwave.workflows WITH (REPEATABLEREAD, ROWLOCK) WHERE workflow_id = @id",
            connection, transaction);
        command.Parameters.AddWithValue("id", workflowId);
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) switch
        {
            null => WorkflowEnqueueResult.WorkflowNotFound,
            DBNull => WorkflowEnqueueResult.Ok,
            _ => WorkflowEnqueueResult.WorkflowCancelled,
        };
    }

    /// <inheritdoc/>
    public async ValueTask<bool> MarkWorkflowCancelledAsync(
        Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "UPDATE backwave.workflows SET cancelled_at = COALESCE(cancelled_at, @now) WHERE workflow_id = @id",
            connection);
        command.Parameters.AddWithValue("id", workflowId);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private async ValueTask<bool> WorkflowExistsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT 1 FROM backwave.workflows WHERE workflow_id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", workflowId);
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async ValueTask<bool> JobExistsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid jobId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT 1 FROM backwave.jobs WHERE job_id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", jobId);
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>The ids among <paramref name="jobIds"/> that are already members of the workflow.</summary>
    private async ValueTask<HashSet<Guid>> ExistingMembersAsync(
        SqlConnection connection, SqlTransaction transaction, Guid workflowId, IReadOnlyList<Guid> jobIds,
        CancellationToken cancellationToken)
    {
        var members = new HashSet<Guid>();
        foreach (var slice in jobIds.Chunk(MaxIdsPerCommand))
        {
            await using var command = Cmd(
                $"SELECT job_id FROM backwave.jobs WHERE job_id IN ({ParameterList("p", slice.Length)}) AND workflow_id = @id",
                connection, transaction);
            command.Parameters.AddWithValue("id", workflowId);
            AddIdList(command, "p", slice);
            await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(reader.GetGuid(0));
            }
        }
        return members;
    }

    /// <summary>
    /// Orders members so every member follows its in-batch parents (Kahn's algorithm); mirrors
    /// <c>InMemoryJobStore.TopologicallyOrdered</c>. Parents NOT in this batch (an append's existing
    /// members) are already inserted, so they impose no ordering. Insertion order breaks ties.
    /// </summary>
    private static IReadOnlyList<NewJob> TopologicallyOrdered(IReadOnlyList<NewJob> members)
    {
        var byId = members.ToDictionary(m => m.JobId);
        var indegree = members.ToDictionary(m => m.JobId, m => m.Parents.Count(byId.ContainsKey));
        var ready = new Queue<NewJob>(members.Where(m => indegree[m.JobId] == 0));
        var children = new Dictionary<Guid, List<Guid>>();
        foreach (var m in members)
        {
            foreach (var p in m.Parents.Where(byId.ContainsKey))
            {
                (children.TryGetValue(p, out var list) ? list : children[p] = []).Add(m.JobId);
            }
        }

        var ordered = new List<NewJob>(members.Count);
        while (ready.Count > 0)
        {
            var m = ready.Dequeue();
            ordered.Add(m);
            if (children.TryGetValue(m.JobId, out var kids))
            {
                foreach (var kid in kids)
                {
                    if (--indegree[kid] == 0)
                    {
                        ready.Enqueue(byId[kid]);
                    }
                }
            }
        }
        if (ordered.Count != members.Count)
        {
            // Kahn's algorithm drains every member unless a cycle holds some of them back, and the
            // builder rejects a cycle long before this point, so a shortfall means the graph reached the
            // store unvalidated. The old fallback inserted in the caller's order instead, which put a
            // member ahead of its own parent and had the insert refused a few lines below - naming the
            // member as the problem rather than the cycle that is the actual cause. Raise here, at the
            // only point that can still tell the two apart, and before any row is written.
            throw Invariant.Halt(
                InvariantTrigger.WorkflowMemberCycle,
                $"A workflow of {members.Count} member(s) ordered only {ordered.Count} of them, " +
                "so its in-batch dependency edges hold a cycle.");
        }

        return ordered;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowSnapshot>> ListWorkflowsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Each Workflow's status is a projection of its members' states (ADR 0023). One pass over the
        // member states grouped by workflow_id, joined to the Workflows rows. Ordered by created_at
        // (oldest first), workflow_id as the stable tiebreak — identical to the In-Memory listing.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var statesByWorkflow = new Dictionary<Guid, List<JobState>>();
        await using (var members = Cmd(
            "SELECT workflow_id, state FROM backwave.jobs WHERE workflow_id IS NOT NULL", connection))
        {
            await using var reader = await members.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var wf = reader.GetGuid(0);
                (statesByWorkflow.TryGetValue(wf, out var list) ? list : statesByWorkflow[wf] = [])
                    .Add(ReadState(reader, 1));
            }
        }

        var snapshots = new List<WorkflowSnapshot>();
        await using (var workflows = Cmd(
            "SELECT workflow_id, name, created_at, restarted_from FROM backwave.workflows " +
            "ORDER BY created_at, workflow_id", connection))
        {
            await using var reader = await workflows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var workflowId = reader.GetGuid(0);
                var states = statesByWorkflow.GetValueOrDefault(workflowId) ?? [];
                snapshots.Add(new WorkflowSnapshot
                {
                    WorkflowId = workflowId,
                    Name = reader.IsDBNull(1) ? null : reader.GetString(1),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(2),
                    Status = WorkflowStatusProjection.Project(states),
                    MemberCount = states.Count,
                    RestartedFrom = reader.IsDBNull(3) ? null : reader.GetGuid(3),
                });
            }
        }
        return snapshots;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowSnapshot>> ListWorkflowsAsync(
        WorkflowListQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Keyset on (created_at, workflow_id): the cursor is a position, not a row, so a purged
        // cursor workflow still resumes exactly where it would have sat. Only the page's member
        // states are read, so the work is bounded by the page, not the store. The tiebreak follows
        // uniqueidentifier order, which the ORDER BY and the cursor predicate share.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var newestFirst = query.SortDirection == WorkflowSortDirection.NewestFirst;
        var page = new List<(Guid WorkflowId, string? Name, DateTimeOffset CreatedAt, Guid? RestartedFrom)>();
        await using (var workflows = new SqlCommand { Connection = connection })
        {
            var where = string.Empty;
            if (query.After is { } after)
            {
                where = newestFirst
                    ? "WHERE created_at < @at OR (created_at = @at AND workflow_id < @id) "
                    : "WHERE created_at > @at OR (created_at = @at AND workflow_id > @id) ";
                workflows.Parameters.Add("at", SqlDbType.DateTimeOffset).Value = after.CreatedAt;
                workflows.Parameters.AddWithValue("id", after.WorkflowId);
            }
            var order = newestFirst ? "ORDER BY created_at DESC, workflow_id DESC" : "ORDER BY created_at, workflow_id";
            workflows.CommandText = _schema.Rewrite(
                $"SELECT TOP (@take) workflow_id, name, created_at, restarted_from FROM backwave.workflows {where}{order}");
            workflows.Parameters.AddWithValue("take", query.ClampedMaxResults(options.Bounds));
            await using var reader = await workflows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                page.Add((
                    reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetFieldValue<DateTimeOffset>(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3)));
            }
        }

        var statesByWorkflow = new Dictionary<Guid, List<JobState>>();
        if (page.Count > 0)
        {
            var ids = page.Select(w => w.WorkflowId).ToList();
            await using var members = Cmd(
                $"SELECT workflow_id, state FROM backwave.jobs WHERE workflow_id IN ({ParameterList("w", ids.Count)})", connection);
            AddIdList(members, "w", ids);
            await using var reader = await members.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var wf = reader.GetGuid(0);
                (statesByWorkflow.TryGetValue(wf, out var list) ? list : statesByWorkflow[wf] = [])
                    .Add(ReadState(reader, 1));
            }
        }

        var snapshots = new List<WorkflowSnapshot>(page.Count);
        foreach (var w in page)
        {
            var states = statesByWorkflow.GetValueOrDefault(w.WorkflowId) ?? [];
            snapshots.Add(new WorkflowSnapshot
            {
                WorkflowId = w.WorkflowId,
                Name = w.Name,
                CreatedAt = w.CreatedAt,
                Status = WorkflowStatusProjection.Project(states),
                MemberCount = states.Count,
                RestartedFrom = w.RestartedFrom,
            });
        }
        return snapshots;
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowGraph?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        string? name;
        DateTimeOffset createdAt;
        Guid? restartedFrom;
        await using (var row = Cmd(
            "SELECT name, created_at, restarted_from FROM backwave.workflows WHERE workflow_id = @id", connection))
        {
            row.Parameters.AddWithValue("id", workflowId);
            await using var reader = await row.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            name = reader.IsDBNull(0) ? null : reader.GetString(0);
            createdAt = reader.GetFieldValue<DateTimeOffset>(1);
            restartedFrom = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        }

        // Members in enqueue order ([sequence]); the graph stays total because the structural edges are
        // never deleted (unlike job_parents). Hydrate Tags so a member's full JobRecord matches reads.
        var members = new List<JobRecord>();
        await using (var memberRows = Cmd(
            $"SELECT {JobColumns} FROM backwave.jobs WHERE workflow_id = @id ORDER BY [sequence]", connection))
        {
            memberRows.Parameters.AddWithValue("id", workflowId);
            await using var reader = await memberRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(ReadJob(reader));
            }
        }
        var hydrated = await WithTagsAsync(connection, members, cancellationToken).ConfigureAwait(false);

        var edges = new List<WorkflowEdge>();
        await using (var edgeRows = Cmd(
            "SELECT parent_id, child_id FROM backwave.workflow_edges WHERE workflow_id = @id " +
            "ORDER BY parent_id, child_id", connection))
        {
            edgeRows.Parameters.AddWithValue("id", workflowId);
            await using var reader = await edgeRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                edges.Add(new WorkflowEdge(reader.GetGuid(0), reader.GetGuid(1)));
            }
        }

        return new WorkflowGraph
        {
            WorkflowId = workflowId,
            Name = name,
            CreatedAt = createdAt,
            Status = WorkflowStatusProjection.Project(hydrated.Select(m => m.State)),
            Members = hydrated,
            Edges = edges,
            RestartedFrom = restartedFrom,
        };
    }

    /// <inheritdoc/>
    public async ValueTask<DependencyEdges> GetDependencyEdgesAsync(
        Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Edges are deleted as each parent terminates (§5.6 latch cascade), so a child's surviving
        // parent_id rows are exactly its still-gating parents — never the full original set (ADR 0009).
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var gatingParents = new List<Guid>();
        await using (var parents = Cmd(
            "SELECT parent_id FROM backwave.job_parents WHERE child_id = @id ORDER BY parent_id", connection))
        {
            parents.Parameters.AddWithValue("id", jobId);
            await using var reader = await parents.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                gatingParents.Add(reader.GetGuid(0));
            }
        }

        var children = new List<Guid>();
        await using (var childRows = Cmd(
            "SELECT child_id FROM backwave.job_parents WHERE parent_id = @id ORDER BY child_id", connection))
        {
            childRows.Parameters.AddWithValue("id", jobId);
            await using var reader = await childRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                children.Add(reader.GetGuid(0));
            }
        }
        return new DependencyEdges(gatingParents, children);
    }

    // ── §5.11 Retention sweep ───────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<int> PurgeTerminalAsync(
        TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs,
        CancellationToken cancellationToken = default)
    {
        using var activity = SqlServerDiagnostics.StartStore("purge_terminal", JobsCollection);
        try
        {
            return await PurgeTerminalUntracedAsync(stateClass, terminalBefore, maxJobs, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SqlServerDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<int> PurgeTerminalUntracedAsync(
        TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs,
        CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Workflow-aware retention (ADR 0023, §5.11), byte-equivalent to InMemoryJobStore: a NON-workflow
        // job keeps the per-job rule (terminal_at <= @before); a Workflow member is eligible only once the
        // WHOLE Workflow has drained (no member still non-terminal) AND the DRAIN instant — max member
        // terminal_at — is <= @before, so the window starts at the drain point and the graph stays coherent
        // (and materialized for Restart) for the Workflow's whole life. workflow_id is read here at
        // retention time only, never the scheduling hot path.
        // The job delete and the workflow prune below cascade into child tables, and a cascade locks key
        // ranges there. Those keys lead with random job or workflow ids, so a concurrent insert of a
        // transition, tag or edge can land in a gap the sweep holds, and no statement order removes that.
        // So both volunteer as the deadlock victim and replay on a loss, while an enqueue or an append can
        // ride a caller's transaction that only the caller can start over. FORCESEEK keeps the delete on the
        // rows it picked: a scan of the target U-locks every live row it passes and waits on any job an
        // append has not committed yet.
        //
        // SQL Server has no row-value comparison, so each key bound is written as a range on terminal_at with a
        // tie-break on sequence, which keeps the seek on (state, terminal_at, sequence).
        var window = PruneBatch;
        if (window < 1 || maxJobs < 1)
        {
            return 0;
        }
        var (stateA, stateB) = stateClass == TerminalStateClass.SucceededOrCancelled
            ? (JobState.Succeeded, JobState.Cancelled)
            : (JobState.DeadLettered, JobState.Quarantined);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var walk = await ReadPurgeWalkAsync(connection, stateClass, cancellationToken).ConfigureAwait(false);
        var from = walk.From;
        PurgeWindow? movingEnd = null;
        await using (var readMovingEnd = Cmd(
            """
            SELECT k.terminal_at, k.[sequence] FROM (
                SELECT a.terminal_at, a.[sequence] FROM (
                    SELECT TOP (@window) terminal_at, [sequence] FROM backwave.jobs
                    WHERE state = @stateA AND terminal_at <= @before
                      AND terminal_at >= @fromAt AND (terminal_at > @fromAt OR [sequence] > @fromSequence)
                    ORDER BY terminal_at, [sequence]) a
                UNION ALL
                SELECT b.terminal_at, b.[sequence] FROM (
                    SELECT TOP (@window) terminal_at, [sequence] FROM backwave.jobs
                    WHERE state = @stateB AND terminal_at <= @before
                      AND terminal_at >= @fromAt AND (terminal_at > @fromAt OR [sequence] > @fromSequence)
                    ORDER BY terminal_at, [sequence]) b
            ) k
            ORDER BY k.terminal_at, k.[sequence]
            OFFSET @skip ROWS FETCH NEXT 1 ROWS ONLY
            """,
            connection))
        {
            readMovingEnd.Parameters.AddWithValue("stateA", (int)stateA);
            readMovingEnd.Parameters.AddWithValue("stateB", (int)stateB);
            readMovingEnd.Parameters.AddWithValue("before", terminalBefore);
            readMovingEnd.Parameters.AddWithValue("fromAt", from.TerminalAt);
            readMovingEnd.Parameters.AddWithValue("fromSequence", from.Sequence);
            readMovingEnd.Parameters.AddWithValue("window", window);
            readMovingEnd.Parameters.AddWithValue("skip", window - 1);
            await using var reader = await readMovingEnd.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                movingEnd = new PurgeWindow(reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt64(1));
            }
        }
        var to = movingEnd ?? new PurgeWindow(terminalBefore, long.MaxValue);
        await using var command = Cmd(
            """
            SET DEADLOCK_PRIORITY LOW;
            DECLARE @region TABLE (job_id uniqueidentifier PRIMARY KEY, workflow_id uniqueidentifier NULL);
            INSERT INTO @region (job_id, workflow_id)
            SELECT newest_a.job_id, newest_a.workflow_id FROM (
                SELECT TOP (@window) job_id, workflow_id FROM backwave.jobs
                WHERE state = @stateA AND terminal_at <= @before
                ORDER BY terminal_at DESC, [sequence] DESC) newest_a
            UNION
            SELECT newest_b.job_id, newest_b.workflow_id FROM (
                SELECT TOP (@window) job_id, workflow_id FROM backwave.jobs
                WHERE state = @stateB AND terminal_at <= @before
                ORDER BY terminal_at DESC, [sequence] DESC) newest_b
            UNION
            SELECT moving_a.job_id, moving_a.workflow_id FROM (
                SELECT TOP (@window) job_id, workflow_id FROM backwave.jobs
                WHERE state = @stateA
                  AND terminal_at >= @fromAt AND (terminal_at > @fromAt OR [sequence] > @fromSequence)
                  AND terminal_at <= @toAt AND (terminal_at < @toAt OR [sequence] <= @toSequence)
                ORDER BY terminal_at, [sequence]) moving_a
            UNION
            SELECT moving_b.job_id, moving_b.workflow_id FROM (
                SELECT TOP (@window) job_id, workflow_id FROM backwave.jobs
                WHERE state = @stateB
                  AND terminal_at >= @fromAt AND (terminal_at > @fromAt OR [sequence] > @fromSequence)
                  AND terminal_at <= @toAt AND (terminal_at < @toAt OR [sequence] <= @toSequence)
                ORDER BY terminal_at, [sequence]) moving_b;
            WITH drained AS (
                SELECT m.workflow_id FROM backwave.jobs m
                WHERE m.workflow_id IS NOT NULL AND m.workflow_id IN (SELECT workflow_id FROM @region)
                GROUP BY m.workflow_id
                HAVING MIN(CASE WHEN m.state IN (3, 4, 5, 6) THEN 1 ELSE 0 END) = 1 AND MAX(m.terminal_at) <= @before
                   AND MAX(CASE WHEN m.state IN (5, 6) THEN 1 ELSE 0 END) = @dead
            ), due AS (
                SELECT job_id FROM @region WHERE workflow_id IS NULL
                UNION ALL
                SELECT m.job_id FROM backwave.jobs m WHERE m.workflow_id IS NOT NULL AND m.workflow_id IN (SELECT workflow_id FROM drained)
            )
            DELETE purge OUTPUT deleted.workflow_id, deleted.job_id
            FROM backwave.jobs purge WITH (FORCESEEK)
            WHERE purge.job_id IN (
                SELECT TOP (@max) j.job_id
                FROM backwave.jobs j WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE j.job_id IN (SELECT job_id FROM due)
                  AND (j.workflow_id IS NOT NULL OR (j.state IN (@stateA, @stateB) AND j.terminal_at <= @before))
                ORDER BY j.terminal_at, j.[sequence]
            )
            """,
            connection);
        command.Parameters.AddWithValue("stateA", (int)stateA);
        command.Parameters.AddWithValue("stateB", (int)stateB);
        command.Parameters.AddWithValue("dead", stateClass == TerminalStateClass.DeadLetteredOrQuarantined ? 1 : 0);
        command.Parameters.AddWithValue("before", terminalBefore);
        command.Parameters.AddWithValue("fromAt", from.TerminalAt);
        command.Parameters.AddWithValue("fromSequence", from.Sequence);
        command.Parameters.AddWithValue("toAt", to.TerminalAt);
        command.Parameters.AddWithValue("toSequence", to.Sequence);
        command.Parameters.AddWithValue("window", window);
        var max = Math.Min(maxJobs, PruneBatch);
        command.Parameters.AddWithValue("max", max);
        var (purged, touched, purgedOutsideWorkflows) = await RetryOnDeadlockAsync(
            async () =>
            {
                var (count, workflows, jobs) = (0, new HashSet<Guid>(), new List<Guid>());
                await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    count++;
                    if (reader.IsDBNull(0))
                    {
                        jobs.Add(reader.GetGuid(1));
                    }
                    else
                    {
                        workflows.Add(reader.GetGuid(0));
                    }
                }
                return (count, workflows, jobs);
            },
            cancellationToken).ConfigureAwait(false);

        await PruneEmptyWorkflowsAsync(connection, touched, purgedOutsideWorkflows, cancellationToken).ConfigureAwait(false);
        await TryMovePurgeWalkAsync(
            connection, stateClass, walk, walk.Next(terminalBefore, movingEnd, batchFilled: purged >= max), cancellationToken)
            .ConfigureAwait(false);
        return purged;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<PurgeWalkStatus>> ListPurgeWalksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT state_class, terminal_at, [sequence], latest_cutoff, stalls, wrapped_cutoff FROM backwave.purge_walks",
            connection);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        var walks = new List<PurgeWalkStatus>();
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            walks.Add(ReadPurgeWalk(reader, 1).ToStatus((TerminalStateClass)reader.GetInt32(0)));
        }
        return walks;
    }

    internal async Task<PurgeWalk> ReadPurgeWalkAsync(
        SqlConnection connection, TerminalStateClass stateClass, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT terminal_at, [sequence], latest_cutoff, stalls, wrapped_cutoff FROM backwave.purge_walks WHERE state_class = @class",
            connection);
        command.Parameters.AddWithValue("class", (int)stateClass);
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPurgeWalk(reader, 0)
            : PurgeWalk.Initial;
    }

    private static PurgeWalk ReadPurgeWalk(SqlDataReader reader, int first) => new(
        new PurgeWindow(reader.GetFieldValue<DateTimeOffset>(first), reader.GetInt64(first + 1)),
        reader.GetFieldValue<DateTimeOffset>(first + 2),
        reader.GetInt32(first + 3),
        reader.IsDBNull(first + 4) ? null : reader.GetFieldValue<DateTimeOffset>(first + 4));

    // HOLDLOCK takes a key-range lock on the missing key, so two calls that both find no row insert it once.
    internal async Task TryMovePurgeWalkAsync(
        SqlConnection connection, TerminalStateClass stateClass, PurgeWalk read, PurgeWalk next,
        CancellationToken cancellationToken)
    {
        if (next == read)
        {
            return;
        }
        await using var command = Cmd(
            """
            UPDATE backwave.purge_walks
            SET terminal_at = @toAt, [sequence] = @toSequence, latest_cutoff = @toLatest, stalls = @toStalls,
                wrapped_cutoff = @toWrapped
            WHERE state_class = @class AND terminal_at = @fromAt AND [sequence] = @fromSequence
              AND latest_cutoff = @fromLatest AND stalls = @fromStalls
              AND (wrapped_cutoff = @fromWrapped OR (wrapped_cutoff IS NULL AND @fromWrapped IS NULL));
            IF @@ROWCOUNT = 0
                INSERT INTO backwave.purge_walks (state_class, terminal_at, [sequence], latest_cutoff, stalls, wrapped_cutoff)
                SELECT @class, @toAt, @toSequence, @toLatest, @toStalls, @toWrapped
                WHERE NOT EXISTS (SELECT 1 FROM backwave.purge_walks WITH (UPDLOCK, HOLDLOCK) WHERE state_class = @class);
            """,
            connection);
        command.Parameters.AddWithValue("class", (int)stateClass);
        command.Parameters.AddWithValue("fromAt", read.From.TerminalAt);
        command.Parameters.AddWithValue("fromSequence", read.From.Sequence);
        command.Parameters.AddWithValue("fromLatest", read.LatestCutoff);
        command.Parameters.AddWithValue("fromStalls", read.Stalls);
        command.Parameters.AddWithValue("toAt", next.From.TerminalAt);
        command.Parameters.AddWithValue("toSequence", next.From.Sequence);
        command.Parameters.AddWithValue("toLatest", next.LatestCutoff);
        command.Parameters.AddWithValue("toStalls", next.Stalls);
        command.Parameters.Add("fromWrapped", SqlDbType.DateTimeOffset).Value = (object?)read.WrappedCutoff ?? DBNull.Value;
        command.Parameters.Add("toWrapped", SqlDbType.DateTimeOffset).Value = (object?)next.WrappedCutoff ?? DBNull.Value;
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // When a Workflow's last member is purged, drop its now-orphaned identity row (structural edges
    // cascade via FK) so the tables never leak rows for Workflows with no surviving jobs. An append
    // holds a shared lock on its workflow row until it commits. XLOCK conflicts with that lock, where
    // UPDLOCK would not, so READPAST skips a row an append is filling, and a later append waits for
    // this batch and then finds no row. The job check runs as its own statement after the lock, so its
    // snapshot sees every append that committed before it. In one DELETE, the check reads the version
    // from before the lock wait and deletes a row an append just committed a job into. The candidates
    // are read without a lock and then locked by key seek: an XLOCK on the scan that filters them is
    // held to commit on every row it reads, so it would block appends and cancels on every live
    // workflow for the whole batch. A replay opens a new transaction and picks its candidates again.
    //
    // A call reads a bounded set of rows whatever the size of the store. It checks the workflows its purge touched,
    // and a window of the next workflows rows in key order. The window finds a row that an earlier call left empty: a
    // crash between the purge and this transaction, a row the lock skipped, or a run whose inbox row another
    // transaction held. The window takes what the touched workflows leave of the batch, but never less than a tenth of
    // it, so it moves on while every purge is full, and it starts over at the first key once it reads the last row.
    // So a call deletes at most a batch of empty rows and a tenth more. A second window of the same size finds the
    // inbox rows of runs that have no workflow at all. The windows read their keys WITH (READUNCOMMITTED), so they wait on no lock, and the locks below
    // check each row again.
    //
    // A run's first take inserts its inbox row in the post's own transaction, so the test for a run with no inbox
    // row reads agent_inboxes WITH (READUNCOMMITTED): a row that an open inbox op inserted keeps the segment too.
    //
    // The cascade of a workflows row delete takes key-range locks, so it also locks the next key past the segment's
    // child rows and waits for another run's uncommitted row there. When that wait closes a deadlock cycle with a
    // session at the default deadlock priority, the sweep's LOW priority makes it the victim, and it replays.
    private async Task PruneEmptyWorkflowsAsync(
        SqlConnection connection, IReadOnlyCollection<Guid> touched, IReadOnlyCollection<Guid> purgedOutsideWorkflows,
        CancellationToken cancellationToken)
    {
        var batch = PruneBatch;
        var from = _pruneFrom;
        var next = from;
        await RetryOnDeadlockAsync(
            async () =>
            {
                await using var transaction = (SqlTransaction)await connection
                    .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                List<Guid> touchedList = [.. touched];
                (var candidates, var orphanInboxes, var owners, next) = await ReadPruneWindowsAsync(
                    connection, transaction, from, touchedList, batch, cancellationToken).ConfigureAwait(false);
                var (inboxes, empty) = await LockEmptyWorkflowsAsync(
                    connection, transaction, candidates, orphanInboxes, cancellationToken).ConfigureAwait(false);
                var orphaned = await FindOrphanedBudgetOwnersAsync(
                    connection, transaction, [.. purgedOutsideWorkflows.Union(owners)], cancellationToken).ConfigureAwait(false);
                if (empty.Count + orphaned.Count > 0)
                {
                    await PurgeSegmentBudgetsAsync(connection, transaction, [.. empty, .. orphaned], cancellationToken)
                        .ConfigureAwait(false);
                }
                await DeleteEmptyWorkflowsAsync(connection, transaction, inboxes, empty, cancellationToken)
                    .ConfigureAwait(false);
                await FailpointAsync("workflow-prune", cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        _pruneFrom = next;
    }

    // The purge's and the prune's batch. Each id list the prune binds is one parameter per id, and the touched
    // workflows and the two windows come to at most two batches, so half of MaxIdsPerCommand keeps them under it.
    private int PruneBatch => Math.Min(options.Bounds.MaxPurgeBatch, MaxIdsPerCommand / 2);

    // The keys the prune sweep's next windows start from, as one immutable reference, so a concurrent call never
    // reads a torn pair. A lost update between two calls only moves a window again or once less.
    private PruneWindow _pruneFrom = PruneWindow.Start;

    private sealed record PruneWindow(Guid Workflows, Guid Inboxes, Guid Budgets, Guid Reservations)
    {
        public static readonly PruneWindow Start = new(Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty);

        // What the touched workflows leave of the batch, and at least a tenth of it.
        public static int Size(int batch, int touched) => Math.Max(batch - touched, Math.Max(1, batch / 10));

        // The first size keys of a read of at most size + 1 keys, and the key the next window starts from: the key
        // after them, or the first key of the table when the read reached its end.
        public static (List<Guid> Window, Guid Next) Take(List<Guid> keys, int size) =>
            keys.Count > size ? (keys[..size], keys[size]) : (keys, Guid.Empty);
    }

    private async ValueTask<(List<Guid> Candidates, List<Guid> OrphanInboxes, List<Guid> Owners, PruneWindow Next)> ReadPruneWindowsAsync(
        SqlConnection connection, SqlTransaction transaction, PruneWindow from, List<Guid> touched, int batch,
        CancellationToken cancellationToken)
    {
        var windowSize = PruneWindow.Size(batch, touched.Count);
        await using var command = Cmd(
            """
            SELECT TOP (@windowSize + 1) w.workflow_id FROM backwave.workflows w WITH (READUNCOMMITTED)
            WHERE w.workflow_id >= @workflowsFrom ORDER BY w.workflow_id;
            SELECT TOP (@windowSize + 1) i.run_id FROM backwave.agent_inboxes i WITH (READUNCOMMITTED)
            WHERE i.run_id >= @inboxesFrom ORDER BY i.run_id;
            SELECT DISTINCT TOP (@windowSize + 1) b.workflow_id FROM backwave.agent_budgets b WITH (READUNCOMMITTED)
            WHERE b.workflow_id >= @budgetsFrom ORDER BY b.workflow_id;
            SELECT DISTINCT TOP (@windowSize + 1) r.workflow_id FROM backwave.agent_budget_reservations r WITH (READUNCOMMITTED)
            WHERE r.workflow_id >= @reservationsFrom ORDER BY r.workflow_id;
            """,
            connection, transaction);
        command.Parameters.AddWithValue("windowSize", windowSize);
        command.Parameters.AddWithValue("workflowsFrom", from.Workflows);
        command.Parameters.AddWithValue("inboxesFrom", from.Inboxes);
        command.Parameters.AddWithValue("budgetsFrom", from.Budgets);
        command.Parameters.AddWithValue("reservationsFrom", from.Reservations);
        var (workflowKeys, inboxKeys, budgetKeys, reservationKeys) = (new List<Guid>(), new List<Guid>(), new List<Guid>(), new List<Guid>());
        await using (var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                workflowKeys.Add(reader.GetGuid(0));
            }
            await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                inboxKeys.Add(reader.GetGuid(0));
            }
            await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                budgetKeys.Add(reader.GetGuid(0));
            }
            await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                reservationKeys.Add(reader.GetGuid(0));
            }
        }
        var (workflows, nextWorkflow) = PruneWindow.Take(workflowKeys, windowSize);
        var (orphanInboxes, nextInbox) = PruneWindow.Take(inboxKeys, windowSize);
        var (budgetOwners, nextBudget) = PruneWindow.Take(budgetKeys, windowSize);
        var (reservationOwners, nextReservation) = PruneWindow.Take(reservationKeys, windowSize);
        return ([.. touched.Union(workflows)], orphanInboxes, [.. budgetOwners.Union(reservationOwners)],
            new PruneWindow(nextWorkflow, nextInbox, nextBudget, nextReservation));
    }

    private const string TakenOrNoInbox =
        "e.run_id IN (SELECT run_id FROM @inboxes) " +
        "OR NOT EXISTS (SELECT 1 FROM backwave.agent_inboxes i WITH (READUNCOMMITTED) WHERE i.run_id = e.run_id)";

    // The sweep's locks in the order of a run: the inbox rows, then the workflows rows. A post holds its run's inbox
    // row and nothing on the workflows row, so this keeps the sweep from deleting a segment under an open post and
    // waiting on its signal insert, which deadlocks once the post's transaction appends to the segment. The check
    // after the locks is a new statement, whose read sees every append and every inbox row committed before it.
    private async ValueTask<(List<Guid> Inboxes, List<Guid> Empty)> LockEmptyWorkflowsAsync(
        SqlConnection connection, SqlTransaction transaction, List<Guid> candidates, List<Guid> orphanInboxes,
        CancellationToken cancellationToken)
    {
        var candidateIds = candidates.Count == 0 ? "NULL" : ParameterList("c", candidates.Count);
        var orphanIds = orphanInboxes.Count == 0 ? "NULL" : ParameterList("o", orphanInboxes.Count);
        await using var command = Cmd(
            $"""
            SET DEADLOCK_PRIORITY LOW;
            DECLARE @empty TABLE (workflow_id uniqueidentifier PRIMARY KEY, run_id uniqueidentifier NOT NULL);
            INSERT INTO @empty (workflow_id, run_id)
            SELECT w.workflow_id, {RunOf("w.workflow_id")} FROM backwave.workflows w
            WHERE w.workflow_id IN ({candidateIds})
              AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id);
            DECLARE @runs TABLE (run_id uniqueidentifier PRIMARY KEY);
            INSERT INTO @runs (run_id)
            SELECT run_id FROM @empty
            UNION
            SELECT c.run_id FROM backwave.agent_inboxes c
            WHERE c.run_id IN ({orphanIds})
              AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = c.run_id)
              AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = c.run_id);
            DECLARE @inboxes TABLE (run_id uniqueidentifier PRIMARY KEY);
            INSERT INTO @inboxes (run_id)
            SELECT i.run_id FROM @runs r
            JOIN backwave.agent_inboxes i WITH (UPDLOCK, ROWLOCK, READPAST, FORCESEEK) ON i.run_id = r.run_id;
            DECLARE @candidates TABLE (workflow_id uniqueidentifier PRIMARY KEY);
            INSERT INTO @candidates (workflow_id)
            SELECT e.workflow_id FROM @empty e
            WHERE {TakenOrNoInbox};
            DECLARE @locked TABLE (workflow_id uniqueidentifier PRIMARY KEY);
            INSERT INTO @locked (workflow_id)
            SELECT w.workflow_id FROM @candidates c
            JOIN backwave.workflows w WITH (XLOCK, ROWLOCK, READPAST, FORCESEEK) ON w.workflow_id = c.workflow_id;
            SELECT run_id FROM @inboxes;
            SELECT e.workflow_id FROM (
                SELECT l.workflow_id, {RunOf("l.workflow_id")} AS run_id FROM @locked l
                WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = l.workflow_id)) e
            WHERE {TakenOrNoInbox};
            """,
            connection, transaction);
        AddIdList(command, "c", candidates);
        AddIdList(command, "o", orphanInboxes);
        var (inboxes, empty) = (new List<Guid>(), new List<Guid>());
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            inboxes.Add(reader.GetGuid(0));
        }
        await reader.NextResultCancellableAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            empty.Add(reader.GetGuid(0));
        }
        return (inboxes, empty);
    }

    private async ValueTask DeleteEmptyWorkflowsAsync(
        SqlConnection connection, SqlTransaction transaction, List<Guid> inboxes, List<Guid> empty,
        CancellationToken cancellationToken)
    {
        foreach (var slice in empty.Chunk(MaxIdsPerCommand))
        {
            var ids = ParameterList("w", slice.Length);
            await using var prune = Cmd(
                $"""
                DELETE t FROM backwave.agent_taken_keys t WITH (FORCESEEK)
                JOIN (SELECT a.run_id FROM backwave.agent_run_attributes a WHERE a.workflow_id IN ({ids}) AND a.run_id IS NOT NULL
                      UNION
                      SELECT s.run_id FROM backwave.agent_signals s WHERE s.workflow_id IN ({ids})) r ON r.run_id = t.run_id
                WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a
                                  WHERE a.run_id = t.run_id AND a.workflow_id NOT IN ({ids}))
                  AND NOT EXISTS (SELECT 1 FROM backwave.agent_signals s WHERE s.run_id = t.run_id AND s.workflow_id NOT IN ({ids}));
                DELETE u FROM backwave.agent_runs u WITH (FORCESEEK)
                JOIN (SELECT a.run_id FROM backwave.agent_run_attributes a WHERE a.workflow_id IN ({ids}) AND a.run_id IS NOT NULL) r
                    ON r.run_id = u.run_id
                WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a
                                  WHERE a.run_id = u.run_id AND a.workflow_id NOT IN ({ids}));
                DELETE w FROM backwave.workflows w WITH (FORCESEEK) WHERE w.workflow_id IN ({ids});
                """,
                connection, transaction);
            AddIdList(prune, "w", slice);
            await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (inboxes.Count > 0)
        {
            var runs = ParameterList("run", inboxes.Count);
            await using var dropInboxes = Cmd(
                $"""
                DELETE t FROM backwave.agent_taken_keys t WITH (FORCESEEK)
                WHERE t.run_id IN ({runs})
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = t.run_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = t.run_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.agent_signals s WHERE s.run_id = t.run_id);
                DELETE i FROM backwave.agent_inboxes i WITH (FORCESEEK)
                WHERE i.run_id IN ({runs})
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = i.run_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = i.run_id);
                """,
                connection, transaction);
            AddIdList(dropInboxes, "run", inboxes);
            await dropInboxes.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ── §5.13 Observer-delivery capability (ADR 0017) ────────────────────────────
    //
    // The leaderless, at-least-once walk of the Transition Log, mirroring the In-Memory reference
    // (InMemoryJobStore). The same claim/lease spine as job claiming: the Observer's row in
    // backwave.observers is held under UPDLOCK for the whole claim/report transaction, so exactly one
    // node advances a given Observer's cursor at a time — single delivery in the happy path, leaderless
    // redelivery on a lapsed Lease (ADR 0006). The global Position lives on job_transitions; the
    // per-(Observer, Position) attempt/resolution bookkeeping lives in backwave.observer_deliveries.

    /// <inheritdoc/>
    public async ValueTask<ObserverClaim> ClaimObserverDeliveriesAsync(
        ObserverClaimRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Ensure the row exists, then lock it: the lock is what gives single delivery while staying
        // leaderless — concurrent claimers of one Observer serialize here, not on a leader election.
        await using (var ensure = Cmd(
            "IF NOT EXISTS (SELECT 1 FROM backwave.observers WHERE observer_id = @id) " +
            "INSERT INTO backwave.observers (observer_id) VALUES (@id)",
            connection, transaction))
        {
            ensure.Parameters.AddWithValue("id", request.ObserverId);
            await ensure.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        long cursor;
        string? leaseOwner;
        DateTimeOffset? leaseExpiry;
        bool resolvedAboveCursor;
        await using (var locked = Cmd(
            "SELECT cursor_pos, lease_owner, lease_expiry, CAST(CASE WHEN EXISTS (SELECT 1 FROM backwave.observer_deliveries d " +
            "WHERE d.observer_id = @id AND d.resolution <> 0) THEN 1 ELSE 0 END AS bit) " +
            "FROM backwave.observers WITH (UPDLOCK, ROWLOCK) WHERE observer_id = @id",
            connection, transaction))
        {
            locked.Parameters.AddWithValue("id", request.ObserverId);
            await using var reader = await locked.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                // Degrade, not Halt. The only caller of this path is the observer dispatch pump, which is
                // fail-soft on purpose: it catches every exception without reading a trigger, logs it, and
                // re-polls. A throw here therefore stops nothing and comes back every poll with the write
                // aborted, which is worse than the benign branch. Counting it keeps the signal without the
                // loop; arming it is a decision for whoever gives that pump a channel to fail-stop on.
                // The action belongs to that caller, not to the store, so all four adapters degrade here.
                Invariant.Degrade(
                    _logger, InvariantTrigger.GuaranteedRowAbsent,
                    $"Observer '{request.ObserverId}' has no row immediately after this transaction ensured one.");
                return ObserverClaim.None(request.ObserverId);
            }
            cursor = reader.GetInt64(0);
            leaseOwner = reader.IsDBNull(1) ? null : reader.GetString(1);
            leaseExpiry = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
            resolvedAboveCursor = reader.GetBoolean(3);
        }

        // Remember the subscription so cursor advance (on report) can tell matching rows from the ones
        // this Observer ignores. Run config — set every claim, never changes within a run.
        var states = request.States.Select(s => (int)s).ToArray();
        await using (var sub = Cmd(
            "UPDATE backwave.observers SET sub_states = @states, sub_wire_name = @wire, sub_queue = @queue " +
            "WHERE observer_id = @id",
            connection, transaction))
        {
            sub.Parameters.AddWithValue("id", request.ObserverId);
            sub.Parameters.AddWithValue("states", string.Join(',', states));
            sub.Parameters.Add("wire", SqlDbType.NVarChar, -1).Value = (object?)request.WireName ?? DBNull.Value;
            sub.Parameters.Add("queue", SqlDbType.NVarChar, -1).Value = (object?)request.Queue ?? DBNull.Value;
            await sub.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // A live Lease held by a different worker means that node is delivering — back off (§5.13).
        if (leaseOwner is { } held
            && !string.Equals(held, request.WorkerId, StringComparison.Ordinal)
            && leaseExpiry > request.Now)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ObserverClaim.None(request.ObserverId);
        }

        // Matching rows after the cursor, in Position order, that are not yet resolved. The head-of-line
        // block (a Pending row still in its backoff window) is detected in the loop below, not in SQL.
        var candidates = new List<ObserverClaimedDelivery>();
        await using (var scan = Cmd(
            $"""
            SELECT TOP (@take) t.position, t.job_id, t.ordinal, j.wire_name, j.queue, t.state, t.attempt,
                   t.recorded_at, t.failure_detail, d.delivery_attempt, d.next_attempt_at
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            LEFT JOIN backwave.observer_deliveries d ON d.observer_id = @id AND d.position = t.position
            WHERE t.position > @cursor
              AND t.state IN ({StatesInClause(states)})
              AND (@wire IS NULL OR j.wire_name = @wire)
              AND (@queue IS NULL OR j.queue = @queue)
              AND (d.resolution IS NULL OR d.resolution = 0)
            ORDER BY t.position
            """,
            connection, transaction))
        {
            scan.Parameters.AddWithValue("id", request.ObserverId);
            scan.Parameters.AddWithValue("cursor", cursor);
            scan.Parameters.Add("wire", SqlDbType.NVarChar, -1).Value = (object?)request.WireName ?? DBNull.Value;
            scan.Parameters.Add("queue", SqlDbType.NVarChar, -1).Value = (object?)request.Queue ?? DBNull.Value;
            scan.Parameters.AddWithValue("take", Math.Max(0, request.MaxRows));
            await using var reader = await scan.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var nextAttemptAt = reader.IsDBNull(10) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(10);
                // Head-of-line (§0077): a row still in its backoff window holds the cursor — claim
                // nothing past it, so in-order-per-Observer falls out of the single moving cursor.
                if (nextAttemptAt is { } next && next > request.Now)
                {
                    break;
                }
                var priorAttempt = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
                candidates.Add(new ObserverClaimedDelivery(
                    reader.GetInt64(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
                    ReadState(reader, 5), reader.GetInt32(6), reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8), priorAttempt + 1)); // the claim starts a delivery Attempt
            }
        }

        if (candidates.Count == 0)
        {
            // A report stops the cursor at the Commit Horizon, so resolved rows can sit above it with no
            // later report to sweep them.
            if (resolvedAboveCursor)
            {
                await AdvanceObserverCursorAsync(
                    connection, transaction, request.ObserverId, cursor, states, request.WireName, request.Queue,
                    request.Now, cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ObserverClaim.None(request.ObserverId);
        }

        foreach (var delivery in candidates)
        {
            await using var upsert = Cmd(
                """
                UPDATE backwave.observer_deliveries SET delivery_attempt = @attempt, resolution = 0, next_attempt_at = NULL
                WHERE observer_id = @id AND position = @pos;
                IF @@ROWCOUNT = 0
                    INSERT INTO backwave.observer_deliveries (observer_id, position, delivery_attempt, resolution, next_attempt_at)
                    VALUES (@id, @pos, @attempt, 0, NULL);
                """,
                connection, transaction);
            upsert.Parameters.AddWithValue("id", request.ObserverId);
            upsert.Parameters.AddWithValue("pos", delivery.Position);
            upsert.Parameters.AddWithValue("attempt", delivery.DeliveryAttempt);
            await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var lease = Cmd(
            "UPDATE backwave.observers SET lease_owner = @worker, lease_expiry = @expiry WHERE observer_id = @id",
            connection, transaction))
        {
            lease.Parameters.AddWithValue("id", request.ObserverId);
            lease.Parameters.AddWithValue("worker", request.WorkerId);
            lease.Parameters.Add("expiry", SqlDbType.DateTimeOffset).Value = request.Now + request.LeaseDuration;
            await lease.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ObserverClaim(request.ObserverId, Acquired: true, candidates);
    }

    /// <inheritdoc/>
    public async ValueTask ReportObserverDeliveriesAsync(
        ObserverDeliveryReport report, CancellationToken cancellationToken = default)
        => await TryReportObserverDeliveriesAsync(report, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async ValueTask<ObserverReportOutcome> TryReportObserverDeliveriesAsync(
        ObserverDeliveryReport report, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        long cursor = 0;
        string? leaseOwner = null;
        DateTimeOffset? leaseExpiry = null;
        int[] states = [];
        string? wireName = null;
        string? queue = null;
        bool found;
        await using (var locked = Cmd(
            "SELECT cursor_pos, lease_owner, lease_expiry, sub_states, sub_wire_name, sub_queue " +
            "FROM backwave.observers WITH (UPDLOCK, ROWLOCK) WHERE observer_id = @id",
            connection, transaction))
        {
            locked.Parameters.AddWithValue("id", report.ObserverId);
            await using var reader = await locked.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            found = await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
            if (found)
            {
                cursor = reader.GetInt64(0);
                leaseOwner = reader.IsDBNull(1) ? null : reader.GetString(1);
                leaseExpiry = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
                states = ParseStates(reader.GetString(3));
                wireName = reader.IsDBNull(4) ? null : reader.GetString(4);
                queue = reader.IsDBNull(5) ? null : reader.GetString(5);
            }
        }

        // Commit the read lock outside the reader's scope: an open DataReader forbids CommitAsync on the
        // same (non-MARS) connection.
        if (!found)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ObserverReportOutcome.UnknownObserver; // nothing claimed, nothing to resolve
        }

        // Fence (§5.13): only the live claim-Lease holder may resolve deliveries and advance the
        // cursor. Two shapes are refused here and only one of them is a broken invariant.
        //
        // A stale survivor of a lapsed claim reports into the void - its claim Lease simply ran out
        // before the report arrived, so the report changes nothing and at-least-once stays intact.
        // That race is ordinary, so it is counted nowhere: the invariant ledger is the surface a
        // promotion rule reads FOR ZEROS, and a healthy fleet that increments it makes the trigger
        // meaningless.
        //
        // What no legal race produces is a report from a worker that is not the owner while that worker
        // STILL BELIEVED its own claim Lease was live, so two workers believed they held the same
        // observer claim at once. Only that contradiction is counted, and ObserverFence owns the test -
        // the row's own expiry cannot answer it, because a peer that reclaimed this observer after the
        // lapse leaves ITS future expiry here for the old owner's late report to read.
        if (!string.Equals(leaseOwner, report.WorkerId, StringComparison.Ordinal) || leaseExpiry <= report.Now)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (ObserverFence.IsContradiction(report))
            {
                Invariant.Degrade(
                    _logger, InvariantTrigger.ObserverReportFenceRejected,
                    ObserverFence.Detail(report, leaseOwner));
            }
            return ObserverReportOutcome.FenceRejected;
        }

        foreach (var outcome in report.Outcomes)
        {
            var resolution = outcome.Disposition switch
            {
                ObserverDeliveryDisposition.Delivered => 1,
                ObserverDeliveryDisposition.DeadLettered => 2,
                _ => 0, // Retry: held, the cursor will stall on it
            };
            await using var resolve = Cmd(
                "UPDATE backwave.observer_deliveries SET resolution = @resolution, next_attempt_at = @next " +
                "WHERE observer_id = @id AND position = @pos",
                connection, transaction);
            resolve.Parameters.AddWithValue("id", report.ObserverId);
            resolve.Parameters.AddWithValue("pos", outcome.Position);
            resolve.Parameters.AddWithValue("resolution", resolution);
            resolve.Parameters.Add("next", SqlDbType.DateTimeOffset).Value =
                outcome.Disposition == ObserverDeliveryDisposition.Retry && outcome.NextAttemptAt is { } at
                    ? at : DBNull.Value;
            await resolve.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await AdvanceObserverCursorAsync(
            connection, transaction, report.ObserverId, cursor, states, wireName, queue, report.Now, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ObserverReportOutcome.Applied;
    }

    /// <summary>
    /// Sweeps the cursor forward over the contiguous prefix of resolved matching rows — and over every
    /// non-matching row, which needs no delivery — stopping at the first matching row still Pending
    /// (the head-of-line block), and never past the Commit Horizon. A dead-lettered row is recorded
    /// loudly as the cursor passes it. The set-based analogue of the In-Memory reference's row-by-row
    /// sweep; the caller holds the row lock.
    /// </summary>
    private async Task AdvanceObserverCursorAsync(
        SqlConnection connection, SqlTransaction transaction, string observerId, long cursor,
        int[] states, string? wireName, string? queue, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await AdvanceCommitHorizonAsync(connection, transaction, ObserverLogHorizon, cancellationToken).ConfigureAwait(false)
            is not { } horizon)
        {
            return;
        }

        // The first matching row after the cursor still unresolved — the cursor cannot pass it.
        long? block;
        await using (var blockCommand = Cmd(
            $"""
            SELECT MIN(t.position)
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            LEFT JOIN backwave.observer_deliveries d ON d.observer_id = @id AND d.position = t.position
            WHERE t.position > @cursor AND t.position <= @horizon
              AND t.state IN ({StatesInClause(states)})
              AND (@wire IS NULL OR j.wire_name = @wire)
              AND (@queue IS NULL OR j.queue = @queue)
              AND (d.resolution IS NULL OR d.resolution = 0)
            """,
            connection, transaction))
        {
            blockCommand.Parameters.AddWithValue("id", observerId);
            blockCommand.Parameters.AddWithValue("cursor", cursor);
            blockCommand.Parameters.AddWithValue("horizon", horizon);
            blockCommand.Parameters.Add("wire", SqlDbType.NVarChar, -1).Value = (object?)wireName ?? DBNull.Value;
            blockCommand.Parameters.Add("queue", SqlDbType.NVarChar, -1).Value = (object?)queue ?? DBNull.Value;
            var result = await blockCommand.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
            block = result is DBNull or null ? null : (long)result;
        }

        // The cursor sweeps to the last Position before the block (or to the Commit Horizon if nothing blocks).
        long? newCursor;
        await using (var advance = Cmd(
            "SELECT MAX(position) FROM backwave.job_transitions WHERE position > @cursor AND position <= @horizon AND (@block IS NULL OR position < @block)",
            connection, transaction))
        {
            advance.Parameters.AddWithValue("cursor", cursor);
            advance.Parameters.AddWithValue("horizon", horizon);
            advance.Parameters.Add("block", SqlDbType.BigInt).Value = (object?)block ?? DBNull.Value;
            var result = await advance.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
            newCursor = result is DBNull or null ? null : (long)result;
        }

        // Counted, not thrown: this runs under the fail-soft observer pump, which catches without a
        // trigger, so a throw would only abort the report's write and return on the next poll. The
        // branch below already holds the cursor where it is, which is the safe outcome either way.
        // The action belongs to that caller, not to the store, so all four adapters degrade here.
        if (newCursor is { } regressed && regressed < cursor)
        {
            Invariant.Degrade(
                _logger, InvariantTrigger.ObserverCursorRegressed,
                $"Observer '{observerId}' would move its cursor from {cursor} back to {regressed}; the advance selects MAX(position) strictly greater than the cursor.");
        }
        if (newCursor is not { } target || target <= cursor)
        {
            return; // nothing to sweep — the block (or the absence of new rows) holds the cursor
        }

        // Record dead-lettered rows the cursor is about to pass — loudly, never silently dropped.
        await using (var deadLetter = Cmd(
            """
            INSERT INTO backwave.observer_dead_letters
                (observer_id, position, job_id, ordinal, state, attempt, delivery_attempts, dead_lettered_at)
            SELECT @id, t.position, t.job_id, t.ordinal, t.state, t.attempt, d.delivery_attempt, @now
            FROM backwave.job_transitions t
            JOIN backwave.observer_deliveries d ON d.observer_id = @id AND d.position = t.position
            WHERE t.position > @cursor AND t.position <= @target AND d.resolution = 2
              AND NOT EXISTS (
                  SELECT 1 FROM backwave.observer_dead_letters x WHERE x.observer_id = @id AND x.position = t.position)
            """,
            connection, transaction))
        {
            deadLetter.Parameters.AddWithValue("id", observerId);
            deadLetter.Parameters.AddWithValue("cursor", cursor);
            deadLetter.Parameters.AddWithValue("target", target);
            deadLetter.Parameters.Add("now", SqlDbType.DateTimeOffset).Value = now;
            await deadLetter.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // The swept rows are all resolved now — drop their in-flight bookkeeping.
        await using (var sweep = Cmd(
            "DELETE FROM backwave.observer_deliveries WHERE observer_id = @id AND position <= @target",
            connection, transaction))
        {
            sweep.Parameters.AddWithValue("id", observerId);
            sweep.Parameters.AddWithValue("target", target);
            await sweep.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var move = Cmd(
            "UPDATE backwave.observers SET cursor_pos = @target WHERE observer_id = @id",
            connection, transaction))
        {
            move.Parameters.AddWithValue("id", observerId);
            move.Parameters.AddWithValue("target", target);
            var moved = await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            if (moved != 1)
            {
                // Counted, not thrown, for the same reason the regression check above is: the fail-soft
                // observer pump swallows the throw and re-polls, so the only effect would be to abort
                // this report's write once per poll.
                Invariant.Degrade(
                    _logger, InvariantTrigger.UnexpectedAffectedRowCount,
                    $"Moving the cursor of observer '{observerId}' affected {moved} rows; the row is held under UPDLOCK by this transaction, so exactly 1 is the only possible count.");
            }
        }
    }

    internal sealed record CommitHorizonLog(string Log, string Position, string Row, string Resource, string Register)
    {
        // Under RCSI each statement reads its own snapshot, so P is fixed before a probe runs. APPLOCK_TEST
        // takes no lock.
        public string Step { get; } =
            $"""
            DECLARE @epoch smallint, @candidate bigint, @horizon bigint, @max bigint;
            SELECT @epoch = epoch, @candidate = candidate_pos, @horizon = horizon_pos
            FROM backwave.{Row} WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE id = 1;
            IF @epoch IS NULL
                SELECT NULL, NULL, horizon_pos FROM backwave.{Row} WHERE id = 1;
            ELSE
            BEGIN
                SELECT @max = COALESCE(MAX({Position}), 0) FROM {Log};
                SELECT @epoch, @candidate, @horizon, @max,
                       APPLOCK_TEST(N'public', CASE @epoch WHEN 0 THEN N'{Resource}.1' ELSE N'{Resource}.0' END,
                                    N'Exclusive', N'Transaction'),
                       APPLOCK_TEST(N'public', CASE @epoch WHEN 0 THEN N'{Resource}.0' ELSE N'{Resource}.1' END,
                                    N'Exclusive', N'Transaction');
            END
            """;

        public string Write { get; } =
            $"UPDATE backwave.{Row} SET epoch = @epoch, candidate_pos = @candidate, horizon_pos = @horizon WHERE id = 1";
    }

    internal static readonly CommitHorizonLog ObserverLogHorizon = new(
        "backwave.job_transitions", "position", "observer_log_horizon", "backwave.observer_log", RegisterTransitionWriter);

    // A property, so it never reads a horizon that another part of the class has not initialized yet.
    internal static CommitHorizonLog[] CommitHorizonLogs => [ObserverLogHorizon, AuditHorizon];

    private async Task<long?> AdvanceCommitHorizonAsync(
        SqlConnection connection, SqlTransaction transaction, CommitHorizonLog log, CancellationToken cancellationToken)
    {
        CommitHorizon state;
        long maxPosition;
        bool previousFree;
        bool currentFree;
        await using (var step = Cmd(log.Step, connection, transaction))
        {
            await using var reader = await step.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                Invariant.Degrade(
                    _logger, InvariantTrigger.GuaranteedRowAbsent,
                    $"The commit horizon row {log.Row} is missing; the schema migration seeds it and nothing deletes it.");
                return null;
            }
            if (reader.IsDBNull(0))
            {
                return reader.GetInt64(2);
            }
            state = new CommitHorizon(
                reader.GetInt16(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt64(2));
            maxPosition = reader.GetInt64(3);
            previousFree = reader.GetInt32(4) == 1;
            currentFree = reader.GetInt32(5) == 1;
        }

        var next = state.Advance(maxPosition, previousFree, currentFree);
        if (next != state)
        {
            await using var write = Cmd(log.Write, connection, transaction);
            write.Parameters.Add("epoch", SqlDbType.SmallInt).Value = (short)next.Epoch;
            write.Parameters.Add("candidate", SqlDbType.BigInt).Value = (object?)next.Candidate ?? DBNull.Value;
            write.Parameters.Add("horizon", SqlDbType.BigInt).Value = next.Horizon;
            await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return next.Horizon;
    }

    /// <summary>Renders a JobState int list as a SQL IN body; an empty subscription matches nothing.</summary>
    private static string StatesInClause(int[] states) => states.Length == 0 ? "NULL" : string.Join(',', states);

    private static int[] ParseStates(string states) => states.Length == 0
        ? []
        : states.Split(',').Select(int.Parse).ToArray();

    /// <inheritdoc/>
    public async ValueTask<long> GetObserverCursorAsync(string observerId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT cursor_pos FROM backwave.observers WHERE observer_id = @id", connection);
        command.Parameters.AddWithValue("id", observerId);
        var result = await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
        return result is DBNull or null ? -1L : (long)result;
    }

    /// <inheritdoc/>
    public async ValueTask<ObserverLag> GetObserverLagAsync(
        ObserverLagRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var states = request.States.Select(s => (int)s).ToArray();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Subscription-aware backlog: matching transitions the durable cursor has not advanced past.
        // The cursor is -1 when the observer has never delivered, so every matching row counts.
        await using var command = Cmd(
            $"""
            WITH cur AS (
                SELECT COALESCE((SELECT cursor_pos FROM backwave.observers WHERE observer_id = @id), -1) AS pos
            )
            SELECT (SELECT pos FROM cur), COUNT_BIG(t.position), MIN(t.recorded_at)
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            WHERE t.position > (SELECT pos FROM cur)
              AND t.state IN ({StatesInClause(states)})
              AND (@wire IS NULL OR j.wire_name = @wire)
              AND (@queue IS NULL OR j.queue = @queue)
            """,
            connection);
        command.Parameters.AddWithValue("id", request.ObserverId);
        command.Parameters.AddWithValue("wire", (object?)request.WireName ?? DBNull.Value);
        command.Parameters.AddWithValue("queue", (object?)request.Queue ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            // Degrade, not Halt. This is a Monitor read, reached from the dashboard and the MCP tools
            // rather than from any pump, so a throw here fail-stops nothing and surfaces as a failed
            // request. The reply is the same one the aggregate gives for an observer with no row.
            // The action belongs to that caller, not to the store, so all four adapters degrade here.
            Invariant.Degrade(
                _logger, InvariantTrigger.GuaranteedRowAbsent,
                $"The lag aggregate for observer '{request.ObserverId}' returned no row; an ungrouped aggregate always returns exactly one.");
            return new ObserverLag(-1, 0, null);
        }
        var oldest = reader.IsDBNull(2) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(2);
        return new ObserverLag(reader.GetInt64(0), (int)reader.GetInt64(1), oldest);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ObserverDeadLetterRecord>> ListObserverDeadLettersAsync(
        string observerId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT position, job_id, ordinal, state, attempt, delivery_attempts, dead_lettered_at
            FROM backwave.observer_dead_letters WHERE observer_id = @id ORDER BY position
            """,
            connection);
        command.Parameters.AddWithValue("id", observerId);

        var records = new List<ObserverDeadLetterRecord>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new ObserverDeadLetterRecord(
                reader.GetInt64(0), reader.GetGuid(1), reader.GetInt64(2), ReadState(reader, 3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetFieldValue<DateTimeOffset>(6)));
        }
        return records;
    }

    // ── §5.14 Pump Status ───────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask WritePumpStatusesAsync(
        IReadOnlyList<PumpStatus> statuses, DateTimeOffset reapBefore, int maxReap,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var payload = JsonSerializer.Serialize(statuses.Select(status => new PumpStatusRow(
            status.WorkerId, status.WorkerGroup, (int)status.State, status.FaultType, status.Trigger?.ToString(),
            status.ReportedAt, (int)status.ReportInterval.TotalMilliseconds)));

        // Two writes for one worker id can race, as when a stopping process writes while its loop write is
        // in flight. Both can pass NOT EXISTS before either commits, so the loser fails on the primary key
        // and runs again: the rerun finds the winner's row and takes the UPDATE, which keeps the newer
        // write. A range lock on the probe would serialize them instead, but it would also lock the gap a
        // peer inserts its own new key into. The payload leads a loop join, so the UPDATE seeks each of its
        // own rows: a scan would take a U lock on a peer's row and wait for that peer's commit while the
        // peer waits for ours.
        //
        // The reap reads its candidates off the reported_at index with no locks (RCSI), then deletes them
        // through the clustered key. A writer locks its row's clustered key and then its reported_at
        // index key, so a delete that locked the index key first would close a cycle with a writer that
        // is rewriting a stale row. READPAST skips a row a writer holds: that row is being rewritten,
        // so it is not dead. The recheck of reported_at keeps a row rewritten since the candidate read.
        // A SET inside the parameterized batch reverts when the batch ends.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SET XACT_ABORT ON;
            DECLARE @batch TABLE (
                worker_id nvarchar(450) PRIMARY KEY, worker_group nvarchar(450), state int,
                fault_type nvarchar(450), invariant_trigger nvarchar(128), reported_at datetimeoffset(7),
                report_interval_ms int);
            INSERT INTO @batch
            SELECT * FROM OPENJSON(@payload)
                WITH (worker_id nvarchar(450) '$.WorkerId', worker_group nvarchar(450) '$.WorkerGroup',
                      state int '$.State', fault_type nvarchar(450) '$.FaultType',
                      invariant_trigger nvarchar(128) '$.Trigger', reported_at datetimeoffset(7) '$.ReportedAt',
                      report_interval_ms int '$.ReportIntervalMs');

            BEGIN TRANSACTION;
            UPDATE p
            SET worker_group = b.worker_group, state = b.state, fault_type = b.fault_type,
                invariant_trigger = b.invariant_trigger, reported_at = b.reported_at,
                report_interval_ms = b.report_interval_ms
            FROM @batch b
            INNER LOOP JOIN backwave.pumps p ON p.worker_id = b.worker_id
            WHERE p.reported_at <= b.reported_at;
            INSERT INTO backwave.pumps
                (worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms)
            SELECT b.worker_id, b.worker_group, b.state, b.fault_type, b.invariant_trigger, b.reported_at,
                   b.report_interval_ms
            FROM @batch b
            WHERE NOT EXISTS (SELECT 1 FROM backwave.pumps p WHERE p.worker_id = b.worker_id);
            COMMIT TRANSACTION;

            DECLARE @stale TABLE (worker_id nvarchar(450) PRIMARY KEY);
            INSERT INTO @stale
            SELECT TOP (@maxReap) worker_id FROM backwave.pumps
            WHERE reported_at < @reapBefore
            ORDER BY reported_at;
            DELETE p
            FROM @stale s
            INNER LOOP JOIN backwave.pumps p WITH (READPAST, ROWLOCK) ON p.worker_id = s.worker_id
            WHERE p.reported_at < @reapBefore;
            """,
            connection);
        command.Parameters.Add("payload", SqlDbType.NVarChar, -1).Value = payload;
        command.Parameters.Add("reapBefore", SqlDbType.DateTimeOffset).Value = reapBefore;
        command.Parameters.AddWithValue("maxReap", maxReap);
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException exception) when (exception.Number is 2627 or 2601)
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<PumpStatus>> ListPumpStatusesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms
            FROM backwave.pumps
            """,
            connection);

        var statuses = new List<PumpStatus>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = (PumpState)reader.GetInt32(2);
            var trigger = reader.IsDBNull(4) ? null : reader.GetString(4);
            statuses.Add(new PumpStatus
            {
                WorkerId = reader.GetString(0),
                WorkerGroup = reader.GetString(1),
                State = Enum.IsDefined(state) ? state : PumpState.Unknown,
                FaultType = reader.IsDBNull(3) ? null : reader.GetString(3),
                Trigger = trigger is not null && Enum.IsDefined(typeof(InvariantTrigger), trigger)
                    ? Enum.Parse<InvariantTrigger>(trigger)
                    : null,
                ReportedAt = reader.GetFieldValue<DateTimeOffset>(5),
                ReportInterval = TimeSpan.FromMilliseconds(reader.GetInt32(6)),
            });
        }
        return statuses;
    }

    // The set-valued status row for the upsert, serialized to JSON and unpacked by OPENJSON.
    // Property names are the OPENJSON '$.X' paths above; the CLR types map to the WITH column types.
    private sealed record PumpStatusRow(
        string WorkerId, string WorkerGroup, int State, string? FaultType, string? Trigger,
        DateTimeOffset ReportedAt, int ReportIntervalMs);

    // ── row mapping ─────────────────────────────────────────────────────────────

    private const string JobColumns =
        "job_id, wire_name, payload, queue, state, due_time, attempt, lease_owner, lease_expiry, " +
        "cancel_requested, terminal_at, terminal_cause, schedule_id, parents_remaining, mode, trace_context, " +
        "[sequence], workflow_id, retry_cause";

    private static JobRecord ReadJob(SqlDataReader reader)
    {
        var storedState = reader.GetInt32(4);
        if (!Enum.IsDefined((JobState)storedState))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"Job {reader.GetGuid(0)} stores state {storedState}, which is not a defined JobState.");
        }
        var storedMode = reader.GetInt32(14);
        if (!Enum.IsDefined((DependencyMode)storedMode))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"Job {reader.GetGuid(0)} stores dependency mode {storedMode}, which is not a defined DependencyMode.");
        }
        return new()
        {
            JobId = reader.GetGuid(0),
            WireName = reader.GetString(1),
            Payload = reader.GetFieldValue<byte[]>(2),
            Queue = reader.GetString(3),
            State = (JobState)storedState,
            DueTime = reader.GetFieldValue<DateTimeOffset>(5),
            Attempt = reader.GetInt32(6),
            LeaseOwner = reader.IsDBNull(7) ? null : reader.GetString(7),
            LeaseExpiry = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            CancelRequested = reader.GetBoolean(9),
            TerminalAt = reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            TerminalCause = reader.IsDBNull(11) ? null : reader.GetString(11),
            ScheduleId = reader.IsDBNull(12) ? null : reader.GetString(12),
            ParentsRemaining = reader.GetInt32(13),
            Mode = (DependencyMode)storedMode,
            TraceContext = reader.IsDBNull(15) ? null : reader.GetString(15),
            Sequence = reader.GetInt64(16),
            WorkflowId = reader.IsDBNull(17) ? null : reader.GetGuid(17),
            RetryCause = ReadRetryCause(reader, 18),
        };
    }

    // The retry cause is nullable (no cause is NULL, never a number), and a stored number outside the
    // enum surfaces as the named violation, the same as an undefined state.
    private static RetryCause? ReadRetryCause(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }
        var storedCause = reader.GetInt32(ordinal);
        if (!Enum.IsDefined((RetryCause)storedCause))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"Job {reader.GetGuid(0)} stores retry cause {storedCause}, which is not a defined RetryCause.");
        }
        return (RetryCause)storedCause;
    }

    // Every read of a state column an out-of-band write can reach goes through here: a value outside the
    // enum surfaces as the named violation, never as a cast that hands the caller an undefined JobState.
    private static JobState ReadState(SqlDataReader reader, int ordinal)
    {
        var storedState = reader.GetInt32(ordinal);
        if (!Enum.IsDefined((JobState)storedState))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"A stored column holds state {storedState}, which is not a defined JobState.");
        }
        return (JobState)storedState;
    }

    // ── Job Tags (ADR 0022) ─────────────────────────────────────────────────────

    /// <summary>
    /// Inserts a Tag set into job_tags within the caller's transaction. Tags are already a set
    /// upstream (JobTags collapses duplicates), so the insert is idempotent-by-construction: a
    /// duplicate (job_id, key, value) converges to the existing row rather than throwing. A Label's
    /// key is the empty-string sentinel; [key]/[value] are bracketed reserved words.
    /// </summary>
    private async Task InsertTagsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid jobId, JobTags tags,
        CancellationToken cancellationToken)
    {
        foreach (var tag in tags)
        {
            // A Tag is being written on THIS process, so latch the tags-in-use signal: every later
            // claim now hydrates without waiting for the periodic probe to notice (issue 0169).
            _tagsInUse = true;
            await using var insert = Cmd(
                """
                INSERT INTO backwave.job_tags (job_id, [key], [value])
                SELECT @id, @key, @value
                WHERE NOT EXISTS (
                    SELECT 1 FROM backwave.job_tags WHERE job_id = @id AND [key] = @key AND [value] = @value)
                """,
                connection, transaction);
            insert.Parameters.AddWithValue("id", jobId);
            insert.Parameters.Add("key", SqlDbType.NVarChar, 200).Value = tag.Key;
            insert.Parameters.Add("value", SqlDbType.NVarChar, 200).Value = tag.Value;
            try
            {
                await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException exception) when (exception.Number is 2627 or 2601)
            {
                // The unlocked NOT EXISTS does not serialize two concurrent writers of the same
                // (job_id, key, value): both can pass it and the loser then hits the primary key. The
                // key is the arbiter — swallowing it converges idempotently, exactly as Postgres's
                // ON CONFLICT DO NOTHING does (issue 0195). Mirrors the jobs-insert catch above.
            }
        }
    }

    // Reads the Tags for a batch of jobs in one round-trip (job_id IN (…)) — never N+1.
    // Reconstructs each set with the empty-string-key ⇒ Label discriminator (ADR 0022). Jobs with
    // no Tags are simply absent from the map.
    private async Task<Dictionary<Guid, JobTags>> HydrateTagsAsync(
        SqlConnection connection, IReadOnlyList<Guid> jobIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, JobTags>();
        if (jobIds.Count == 0)
        {
            return result;
        }
        foreach (var slice in jobIds.Chunk(MaxIdsPerCommand))
        {
            await using var command = Cmd(
                $"SELECT job_id, [key], [value] FROM backwave.job_tags WHERE job_id IN ({ParameterList("id", slice.Length)})",
                connection);
            AddIdList(command, "id", slice);
            await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var jobId = reader.GetGuid(0);
                var key = reader.GetString(1);
                var value = reader.GetString(2);
                var tag = key.Length == 0 ? JobTag.Label(value) : JobTag.Keyed(key, value);
                result[jobId] = (result.TryGetValue(jobId, out var existing) ? existing : JobTags.Empty).With(tag);
            }
        }
        return result;
    }

    /// <summary>Returns the jobs with their Tags hydrated in one batched read (never N+1).</summary>
    private async Task<IReadOnlyList<JobRecord>> WithTagsAsync(
        SqlConnection connection, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
        {
            return jobs;
        }
        var tags = await HydrateTagsAsync(connection, [.. jobs.Select(j => j.JobId)], cancellationToken)
            .ConfigureAwait(false);
        return [.. jobs.Select(j => j with { Tags = tags.TryGetValue(j.JobId, out var set) ? set : JobTags.Empty })];
    }

    // SQL Server accepts at most 2,100 parameters in one command (error 8003). A longer id list is sent in
    // slices of this many ids.
    private const int MaxIdsPerCommand = 2_000;

    // "@p0, @p1, …" — SqlClient has no array parameters; the lists are bounded (§7).
    private static string ParameterList(string prefix, int count)
        => string.Join(", ", Enumerable.Range(0, count).Select(i => $"@{prefix}{i}"));

    private static void AddIdList(SqlCommand command, string prefix, IReadOnlyList<Guid> ids)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            command.Parameters.AddWithValue($"{prefix}{i}", ids[i]);
        }
    }

    private static IReadOnlyList<DateTimeOffset> ParseSkippedTicks(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(e => e.GetDateTimeOffset())];
    }

    private static string RenderSkippedTicks(IReadOnlyList<DateTimeOffset> ticks)
        => "[" + string.Join(",", ticks.Select(t => $"\"{t.ToUniversalTime():O}\"")) + "]";
}
