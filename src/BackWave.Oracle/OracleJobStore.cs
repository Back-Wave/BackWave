using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using BackWave.Core;
using BackWave.Diagnostics;
using BackWave.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Oracle;

/// <summary>
/// The Oracle-backed job store. Construct one with a connection string and register it as your
/// BackWave storage; it persists every job, schedule, and workflow in Oracle. Claim contention is
/// resolved inside the database with FOR UPDATE SKIP LOCKED, so many worker processes can share one
/// database safely, and each multi-step state change runs in a single transaction, so a crash partway
/// through never leaves a half-applied result. The database schema must already exist - apply it as
/// part of your deployment, or set the options to create it on first use.
/// <para>
/// The store opens each connection from its connection string unchanged, so when your app uses the same string,
/// the app and the store share one ODP.NET connection pool, and <c>Max Pool Size</c> caps the sessions of both
/// together. Every string comparison and every sort of text in the store's SQL is binary whatever
/// <c>NLS_COMP</c> and <c>NLS_SORT</c> the session has, so the store returns the same results on a session that
/// your app set to <c>NLS_COMP = LINGUISTIC</c>, or on one with a linguistic <c>NLS_SORT</c> such as
/// <c>GERMAN</c>, which ODP.NET sets on every session of a pool created while the current .NET culture is
/// German. One exception: under <c>NLS_COMP = LINGUISTIC</c>, the prefix match of
/// <see cref="SuggestTagsAsync"/> can leave out a value whose prefix the session's <c>NLS_SORT</c> reads as
/// different letters. The store never changes the NLS settings or the isolation level of a session. These
/// limits remain:
/// <list type="bullet">
/// <item>A pooled Oracle session keeps every <c>ALTER SESSION</c> its last user ran, and ODP.NET resets nothing
///   when a session goes back to the pool. If your app runs <c>ALTER SESSION SET ISOLATION_LEVEL = SERIALIZABLE</c>
///   on a connection from the pool it shares with the store and then closes it, the store's transactions on that
///   session run at SERIALIZABLE, and a claim can fail with ORA-08177 when another session changes a job while
///   the claim waits. Do not leave that setting on a shared pooled session: run
///   <c>ALTER SESSION SET ISOLATION_LEVEL = READ COMMITTED</c> before you close the connection, or start the
///   transaction with <c>BeginTransaction(IsolationLevel.Serializable)</c>, whose level ODP.NET resets when the
///   transaction ends. Or give the store a connection string of its own, such as one with another
///   <c>Max Pool Size</c>: ODP.NET keys a pool on the exact string, so the store then has a pool of its own, and
///   the database holds the sessions of both pools.</item>
/// <item>A call that takes your <see cref="System.Data.Common.DbTransaction"/>, such as a transactional
///   enqueue, runs on your connection, at the isolation level that session has.</item>
/// <item>Inside an ambient <see cref="System.Transactions.TransactionScope"/>, with <c>Enlist</c> at its default
///   of <c>true</c>, the store's connection joins the ambient transaction. ODP.NET gives each connection from one
///   pool that enlists in a transaction the same session, so when your app uses the same connection string, your
///   app and the store share one session in the scope. The store's statements there run at the isolation level
///   of that transaction or session, and a statement that the store runs outside a transaction of its own, such
///   as <see cref="MarkWorkflowCancelledAsync"/> or <see cref="WritePumpStatusesAsync"/>, commits or rolls back
///   with the scope.</item>
/// <item>Inside such a scope, a store call fails with <see cref="NotSupportedException"/> (ORA-50130) while your
///   app holds a connection open in the scope, or after your app opened one from another connection string,
///   because the store's session is then a second session in the transaction and needs a distributed
///   transaction, which ODP.NET supports only on Windows, and there only when
///   <c>TransactionManager.ImplicitDistributedTransactions</c> is <see langword="true"/>. A store call that
///   begins a transaction of its own, such as an enqueue, fails with
///   <see cref="InvalidOperationException"/> (ORA-50006), because the session is already in the ambient
///   transaction. Make those calls after you close your connection or outside the scope, or inside a
///   <c>TransactionScope</c> created with <see cref="System.Transactions.TransactionScopeOption.Suppress"/>.
///   With <c>Enlist=false</c> or <c>Enlist=dynamic</c> in the connection string, the store's connection does not
///   join the scope, and neither call fails.</item>
/// </list>
/// </para>
/// </summary>
/// <param name="options">
/// Connection string and behavior settings for the store. The connection string is required; the
/// remaining settings default to safe production values.
/// </param>
/// <example>
/// <code>
/// services.AddBackWave(backwave =&gt;
/// {
///     backwave.UseStore(new OracleJobStore(new OracleStoreOptions
///     {
///         ConnectionString = connectionString,
///     }));
/// });
/// </code>
/// </example>
public sealed partial class OracleJobStore(OracleStoreOptions options) : IJobStore, IStoreFaultClassifier, IWakeUpHintSource
{
    // The EFFECTIVE Job History Policy: the configured rung with the top one downgraded by the
    // Failure Detail env kill-switch. Resolved once - env is an input to the run.
    private readonly JobHistoryPolicy _historyPolicy = JobHistoryPolicyResolver.Resolve(options.HistoryPolicy);

    // One logger for the whole store, resolved from the configured factory (a no-op logger when none is
    // supplied). Used for the rare Wake-Up Hint channel-fault warning.
    private readonly ILogger _logger =
        options.LoggerFactory?.CreateLogger(OracleDiagnostics.SourceName) ?? NullLogger.Instance;

    private bool _publishFaultLogged;

    // Swaps the canonical 'backwave' schema qualifier for the configured SchemaName in every query
    // and DDL script. The default schema is a zero-cost passthrough.
    private readonly SchemaRewriter _schema = new(options.SchemaName);
    private readonly SemaphoreSlim _readyGate = new(1, 1);
    private bool _ready;

    // The one place an Oracle command is built, so the configured schema is swapped into every query.
    // Every command binds by name (:param), never by position, so a name repeated in the SQL is bound
    // once and reused. Positional (sql, connection[, transaction]) keeps call sites terse.
    private OracleCommand Cmd(string sql, OracleConnection connection, OracleTransaction? transaction = null)
    {
        var command = new OracleCommand(_schema.Rewrite(sql), connection) { BindByName = true };
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }
        return command;
    }

    // The prefetch size for a LOB column the store puts no explicit byte cap on: a Workflow name, a
    // schedule's skipped-tick list. Borrowed from the failure-detail cap, the largest bound the store
    // does enforce on a text column, so an uncapped column still gets a bounded buffer. A longer value
    // reads correctly through the locator at the cost of one trip.
    private int UncappedTextPrefetchBytes => options.Bounds.MaxFailureDetailBytes;

    // Runs a read whose result set carries LOB columns, with both halves of the LOB prefetch set
    // together. Left at its default of 0, InitialLOBFetchSize makes the driver hand back a locator per
    // LOB value, and following it costs a round trip per value - the cost that made a 200-row job page
    // 400 round trips. Setting it alone does not help: FetchSize is a BYTE budget, a prefetched row is
    // orders of magnitude larger, and the fetch array collapses to a single row per trip, trading LOB
    // trips for fetch trips one for one. So the two are set in one place and no call site can get one
    // half right and the other wrong.
    //
    // `prefetchBytes` is the size cap the store already enforces on the largest LOB column the statement
    // selects - bytes for a BLOB, characters for a CLOB. A value over it still reads correctly: the
    // driver falls back to the locator and pays one trip, so this is a latency knob and never a
    // correctness one.
    //
    // `rows` is how many rows the window should hold. RowSize is the driver's own per-row buffer size for
    // this statement, and it cannot exceed the LOB columns at their caps plus the scalars, so the bytes
    // one read command holds in flight are bounded by the row SHAPE and this count - never by how many
    // rows the query returns. That is what keeps a 200-row monitor page from asking for a 26 MB buffer:
    // the page arrives in windows of LobFetchWindowRows rows instead. A read that can match at most one
    // row passes SingleRow, so a primary-key lookup buys no buffer it cannot fill.
    private async Task<OracleDataReader> ExecuteLobReaderAsync(
        OracleCommand command, int prefetchBytes, int rows, CancellationToken cancellationToken)
    {
        command.InitialLOBFetchSize = prefetchBytes;
        var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        // Never shrink the driver's own default; a row too small to reach it fetches as widely as before.
        reader.FetchSize = Math.Max(
            reader.FetchSize, Math.Min((long)reader.RowSize * rows, MaxFetchWindowBytes));
        OracleRoundTrips.RecordFetchWindow(reader.FetchSize);
        return reader;
    }

    // How many rows a page read buffers per fetch trip. A fixed count and not StoreBounds.MaxClaimBatch: that
    // bound is a claim ceiling an operator raises for claim size, and raising it must not grow the buffer of
    // every monitor page. 32 is the claim batch a Worker Group asks for by default.
    private const int LobFetchWindowRows = 32;

    // A read that can match at most one row - a primary-key lookup - wants no more window than that.
    private const int SingleRow = 1;

    // The hard ceiling on one read command's fetch window, whatever the row shape works out to. The
    // window above is derived from RowSize and the store's own size bounds, and every one of those bounds
    // is operator-settable with no validation, so the derivation alone cannot promise a bounded buffer:
    // raising MaxPayloadBytes to 64 MB would have a claim ask the driver to hold 4 GB. This is the
    // backstop that binds regardless. 8 MB sits well above the default job page (about 4.5 MB), so no
    // default configuration ever reaches it, and well below a size that would matter to a host.
    internal const long MaxFetchWindowBytes = 8L * 1024 * 1024;

    // Tags-in-use signal. Under the no-tags configuration the job_tags table is empty, so a claim must
    // not pay an unconditional tag-hydration round-trip. Once any Tag is seen - or written on THIS
    // process - the signal latches true and every later claim hydrates; while false, a single cheap
    // EXISTS probe runs at most once per TagsProbeRefreshMs, amortized across every claim in the
    // window. A stale true merely restores the old unconditional round-trip, so the latch never has to
    // be cleared.
    private const long TagsProbeRefreshMs = 5_000;
    private volatile bool _tagsInUse;
    private long _tagsProbeTicks;

    // Per-Queue unlimited-Queue cache. The Concurrency Limit and Paused flag share one queue_limits
    // row, mutated only by rare operator actions; a claim on a limited or paused Queue must lock and
    // read that row, but the common unlimited, unpaused Queue need not pay the round-trip at all. A
    // claim that observes a Queue unlimited AND unpaused stamps it here with the config generation seen
    // BEFORE the read and the wall-clock tick; a later claim skips the round-trip while that stamp's
    // generation is still current AND it is younger than QueueLimitRefreshMs. The generation fence
    // closes a race the row lock cannot: locking a not-yet-existent queue_limits row locks nothing, so
    // it does not serialize against the FIRST pause/limit insert.
    private const long QueueLimitRefreshMs = 5_000;
    private long _queueConfigGeneration;
    private readonly ConcurrentDictionary<string, QueueConfigStamp> _unlimitedQueues = new();

    // One immutable stamp per cached Queue, read as a single atomic reference: the config generation
    // observed before the read, and the tick the stamp was taken.
    private sealed record QueueConfigStamp(long Generation, long Ticks);

    /// <inheritdoc/>
    public bool SupportsTransactionalEnqueue => true;

    /// <inheritdoc/>
    public JobHistoryPolicy HistoryPolicy => _historyPolicy;

    /// <inheritdoc/>
    public StoreBounds Bounds { get; } =
        RejectClaimBatchPastInListLimit(RejectTagBoundsWiderThanColumn(RejectGovernanceTextWiderThanColumn(options.Bounds)));

    // The job_tags key/value columns are VARCHAR2(256 CHAR) and the schema is BackWave's to version,
    // so on this adapter the tag bounds can only be tightened. A wider bound would pass the enqueue
    // guard and the insert would fail with ORA-12899 instead of the clear error the bound promises -
    // so reject it when the store is created.
    private const int TagColumnLength = 256;

    private static StoreBounds RejectTagBoundsWiderThanColumn(StoreBounds bounds)
    {
        if (bounds.MaxTagKeyLength > TagColumnLength || bounds.MaxTagValueLength > TagColumnLength)
        {
            throw new ArgumentException(
                $"MaxTagKeyLength and MaxTagValueLength cannot exceed {TagColumnLength} on Oracle: the job_tags " +
                $"key and value columns are VARCHAR2({TagColumnLength} CHAR). These bounds can only be tightened on this adapter.",
                nameof(options));
        }
        return bounds;
    }

    // The governance text columns are VARCHAR2(1000 CHAR), so a wider MaxGovernanceTextLength would pass the
    // store's guard and fail the insert with ORA-12899.
    private const int GovernanceTextColumnLength = 1000;

    private static StoreBounds RejectGovernanceTextWiderThanColumn(StoreBounds bounds)
    {
        if (bounds.MaxGovernanceTextLength > GovernanceTextColumnLength)
        {
            throw new ArgumentException(
                $"MaxGovernanceTextLength cannot exceed {GovernanceTextColumnLength} on Oracle: the governance text columns " +
                $"are VARCHAR2({GovernanceTextColumnLength} CHAR). This bound can only be tightened on this adapter.",
                nameof(options));
        }
        return bounds;
    }

    // The claim leases its rows with one UPDATE ... WHERE job_id IN (...) list, and Oracle accepts at most
    // MaxInListIds expressions in one list (ORA-01795). A larger claim ceiling would fail every full claim, so
    // reject it when the store is created.
    private static StoreBounds RejectClaimBatchPastInListLimit(StoreBounds bounds)
    {
        if (bounds.MaxClaimBatch > MaxInListIds)
        {
            throw new ArgumentException(
                $"MaxClaimBatch cannot exceed {MaxInListIds} on Oracle: a claim leases its jobs with one IN list, " +
                $"and Oracle accepts at most {MaxInListIds} expressions in a list (ORA-01795).",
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
                await OracleMigrator.MigrateCoreAsync(
                    options.ConnectionString, options.SchemaName, options.CoordinateMigration,
                    OracleMigrator.StoreRetryBudget, cancellationToken).ConfigureAwait(false);
                BackWaveLog.MigrationApplied(_logger, "oracle");
            }
            await OracleMigrator.VerifySchemaVersionAsync(options.ConnectionString, options.SchemaName, _logger, cancellationToken).ConfigureAwait(false);
            _ready = true;
        }
        finally
        {
            _readyGate.Release();
        }
    }

    private async ValueTask<OracleConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new OracleConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async ValueTask<OracleTransaction> BeginAsync(
        OracleConnection connection, CancellationToken cancellationToken)
        => (OracleTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    // The caller's connection and transaction, when the transaction is one this adapter can enlist in. An
    // OracleTransaction that committed or rolled back has no connection, so this refuses it too.
    private static (OracleConnection Connection, OracleTransaction Transaction) Enlist(
        System.Data.Common.DbTransaction transaction)
        => transaction is OracleTransaction { Connection: { } connection } oracleTransaction
            ? (connection, oracleTransaction)
            : throw new ArgumentException("The Oracle adapter enlists in OracleTransaction instances only.", nameof(transaction));

    private async ValueTask<T> InWriteTransactionAsync<T>(
        System.Data.Common.DbTransaction? transaction, string savepoint,
        Func<OracleConnection, OracleTransaction, ValueTask<(T Result, bool Keep)>> write, CancellationToken cancellationToken,
        Func<OracleConnection, OracleTransaction, ValueTask>? lockFirst = null)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
        {
            return await InSavepointAsync(transaction, savepoint, write, lockFirst).ConfigureAwait(false);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var ownTransaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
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

    // Oracle rolls back only the statement that failed, the victim of a deadlock (ORA-00060) included, so a caller
    // that went on to commit would otherwise commit the statements before it. A rollback to the savepoint can hand
    // the rows the write locked after it to another session. The lock that lockFirst takes comes before the
    // savepoint, so the caller holds it to its commit.
    private static async ValueTask<T> InSavepointAsync<T>(
        System.Data.Common.DbTransaction transaction, string savepoint,
        Func<OracleConnection, OracleTransaction, ValueTask<(T Result, bool Keep)>> write,
        Func<OracleConnection, OracleTransaction, ValueTask>? lockFirst = null)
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
        if (!written.Keep)
        {
            callerTransaction.Rollback(savepoint);
        }
        return written.Result;
    }

    private static void RollBackIgnoringItsOwnFault(OracleTransaction transaction, string savepoint)
    {
        try
        {
            transaction.Rollback(savepoint);
        }
        catch (Exception)
        {
        }
    }

    // Test-only failpoint: a no-op in production (hook null), but a test arms OracleStoreOptions.FaultHook
    // to throw at a named point between the effects of a multi-effect operation, proving the surrounding
    // transaction makes them all-or-nothing.
    private Task FailpointAsync(string name, CancellationToken cancellationToken)
        => options.FaultHook?.Invoke(name, cancellationToken) ?? Task.CompletedTask;

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, options.Bounds.MaxMonitorPageSize);
    }

    // The effective jobs-table name for the db.collection.name span attribute, honoring a custom
    // SchemaName through the same rewrite choke point every query goes through (identity by default).
    private string JobsCollection => _schema.Rewrite("backwave.jobs");

    private static bool IsTransientStoreFault(Exception exception)
        => exception is TimeoutException
           || (exception is OracleException o
               && (OracleFaultCodes.IsConnectivityFault(o.Number) || OracleFaultCodes.IsSessionLimit(o.Number)
                   || OracleFaultCodes.IsDeadlock(o.Number)));

    /// <inheritdoc/>
    public bool IsTransientFault(Exception exception) => IsTransientStoreFault(exception);

    // ODP.NET raises ORA-00001 for a unique/primary-key violation - the dialect's duplicate arbiter,
    // used wherever an unlocked NOT EXISTS guard races a concurrent insert of the same key.
    private static bool IsDuplicate(OracleException exception) => exception.Number == 1;

    // ORA-02291: the parent key of a foreign key is not there.
    private static bool IsMissingParent(OracleException exception) => exception.Number == 2291;

    // ── §5.1 Enqueue ────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<EnqueueResult> EnqueueAsync(
        NewJob job, DateTimeOffset now, System.Data.Common.DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = OracleDiagnostics.StartStore("enqueue", JobsCollection);
        try
        {
            return await EnqueueUntracedAsync(job, now, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<EnqueueResult> EnqueueUntracedAsync(
        NewJob job, DateTimeOffset now, System.Data.Common.DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The parent set is a set: duplicate ids collapse before any rule applies.
        job = job.WithDistinctParents();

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

        return await InWriteTransactionAsync(
                transaction, "enqueue_write",
                async (connection, writing) =>
                    (await EnqueueCoreAsync(connection, writing, job, now, cancellationToken).ConfigureAwait(false), true),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<EnqueueResult> EnqueueCoreAsync(
        OracleConnection connection, OracleTransaction transaction, NewJob job, DateTimeOffset now,
        CancellationToken cancellationToken, Guid? workflowId = null)
    {
        // Lock the parents (if any) so a concurrent terminal transition cannot race the latch we are
        // about to record.
        var pendingParents = new List<Guid>();
        var cancelledByParent = (JobState?)null;
        if (job.Parents.Count > 0)
        {
            // Lock the parent rows one at a time in a single deterministic id order - the same order
            // latch resolution locks child sets - so an enqueue and a concurrent terminal outcome over
            // overlapping rows can never deadlock (sorted-id lock ordering).
            var states = new Dictionary<Guid, JobState>();
            var sortedParents = job.Parents.ToArray();
            Array.Sort(sortedParents);
            foreach (var parentId in sortedParents)
            {
                await using var parent = Cmd(
                    "SELECT state FROM backwave.jobs WHERE job_id = :id FOR UPDATE", connection, transaction);
                parent.Parameters.Add(Raw("id", parentId));
                await using var reader = (OracleDataReader)await parent.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    states[parentId] = (JobState)reader.GetInt32(0);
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
                (job_id, wire_name, payload, trace_context, queue, state, due_time, parents_remaining, job_mode,
                 terminal_at, terminal_cause, workflow_id)
            SELECT :id, :wire, :payload, :trace, :queue, :state, :due, :remaining, :jobMode, :terminalAt, :terminalCause, :workflowId
            FROM dual
            WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = :id)
            """,
            connection, transaction);
        insert.Parameters.Add(Raw("id", job.JobId));
        insert.Parameters.Add(Str("wire", job.WireName));
        insert.Parameters.Add(Blob("payload", job.Payload));
        insert.Parameters.Add(StrN("trace", job.TraceContext));
        insert.Parameters.Add(Str("queue", job.Queue));
        insert.Parameters.Add(Int("state", (int)state));
        insert.Parameters.Add(Tstz("due", job.DueTime));
        insert.Parameters.Add(Int("remaining", pendingParents.Count));
        insert.Parameters.Add(Int("jobMode", (int)job.Mode));
        insert.Parameters.Add(TstzN("terminalAt", cancelledByParent is not null ? now : null));
        insert.Parameters.Add(Clob("terminalCause",
            cancelledByParent is not null ? ParentFailureCause(cancelledByParent.Value) : null));
        // Workflow membership: the immutable scalar, stamped once here at enqueue; null for an ordinary
        // job. The Core never reads it - it lives entirely above the determinism boundary.
        insert.Parameters.Add(RawN("workflowId", workflowId));

        try
        {
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EnqueueResult.Duplicate;
            }
        }
        catch (OracleException exception) when (IsDuplicate(exception))
        {
            // Two concurrent inserts of the same JobId raced past the NOT EXISTS guard; the primary key
            // is the arbiter (the dialect's ON CONFLICT DO NOTHING).
            return EnqueueResult.Duplicate;
        }

        // Crash between the job row and its parent edges: rollback must leave neither.
        await FailpointAsync("enqueue", cancellationToken).ConfigureAwait(false);

        foreach (var parentId in pendingParents)
        {
            await using var edge = Cmd(
                "INSERT INTO backwave.job_parents (parent_id, child_id) VALUES (:parent, :child)",
                connection, transaction);
            edge.Parameters.Add(Raw("parent", parentId));
            edge.Parameters.Add(Raw("child", job.JobId));
            await edge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // Job Tags: the enqueue-time set, in this same transaction so they are visible exactly when the
        // job is - and rolled back with it under Transactional Enqueue.
        await InsertTagsAsync(connection, transaction, [(job.JobId, job.Tags)], cancellationToken)
            .ConfigureAwait(false);

        // Transition Log: the actual resulting state - Scheduled, AwaitingParent, or Cancelled - at
        // Attempt 0, in this same transaction (atomic with the job row, even under Transactional Enqueue).
        await RecordTransitionAsync(connection, transaction, job.JobId, state, attempt: 0, now, cancellationToken)
            .ConfigureAwait(false);

        if (state == JobState.Scheduled && job.DueTime <= now)
        {
            // Wake-Up Hint (§8): DBMS_ALERT.SIGNAL is transactional, so the hint fires on commit -
            // including the caller's own commit under Transactional Enqueue - or never.
            await PublishHintAsync(connection, transaction, job.Queue, cancellationToken).ConfigureAwait(false);
        }
        return EnqueueResult.Ok;
    }

    // Fires a Wake-Up Hint on the Queue through DBMS_ALERT within the caller's transaction. A no-op unless
    // EnableWakeUpHints is on; then it needs an EXECUTE grant on SYS.DBMS_ALERT. The alert name is the
    // channel and the Queue rides in the message, mirroring Postgres pg_notify. SIGNAL takes effect only on
    // commit, so a rolled-back enqueue fires no hint (a hint is an optimization, never truth).
    private async ValueTask PublishHintAsync(
        OracleConnection connection, OracleTransaction transaction, string queue, CancellationToken cancellationToken)
    {
        if (!options.EnableWakeUpHints)
        {
            return;
        }
        try
        {
            await using var signal = Cmd("BEGIN DBMS_ALERT.SIGNAL(:name, :msg); END;", connection, transaction);
            signal.Parameters.Add(Str("name", _schema.HintAlertName));
            signal.Parameters.Add(Str("msg", queue));
            await signal.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            if (!_publishFaultLogged)
            {
                _publishFaultLogged = true;
                BackWaveLog.WakeHintChannelUnavailable(_logger, "oracle", exception);
            }
        }
    }
    // ── §5.2 Claim ──────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobRecord>> ClaimAsync(
        ClaimRequest request, CancellationToken cancellationToken = default)
    {
        using var activity = OracleDiagnostics.StartStore("claim", JobsCollection);
        try
        {
            var (jobs, _) = await ClaimUntracedAsync(request, computeNextDue: false, cancellationToken).ConfigureAwait(false);
            return jobs;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<ClaimResult> ClaimBatchAsync(
        ClaimRequest request, CancellationToken cancellationToken = default)
    {
        using var activity = OracleDiagnostics.StartStore("claim", JobsCollection);
        try
        {
            // Idle-poll next-due: computed on the SAME connection right after the per-queue claims commit,
            // so it reads the post-claim committed snapshot. With Wake-Up Hints off (the default) this
            // value is the sole latency mechanism for an idle backed-off fleet on this adapter; with them
            // on, a DBMS_ALERT signal wakes the pump sooner, but this next-due still bounds the no-hint case.
            var (jobs, nextDue) = await ClaimUntracedAsync(request, computeNextDue: true, cancellationToken).ConfigureAwait(false);
            return new ClaimResult(jobs, nextDue);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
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

            await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

            // Concurrency Limit and Paused flag live in one row: lock it so concurrent claimers of a
            // limited Queue serialize on the slot count and a concurrent Pause is observed atomically. A
            // Queue recently observed unlimited AND unpaused skips this round-trip and the lock entirely -
            // the common case pays nothing; see _unlimitedQueues.
            var slots = int.MaxValue;
            var paused = false;
            int? configured = null;
            if (!IsCachedUnlimited(queue))
            {
                // Serialize claim-vs-first-config on the row lock (best-effort while no row exists yet):
                // an existing queue_limits row is locked FOR UPDATE so a claim and a concurrent limit/pause
                // change serialize. Scoped to the read path: a cached unlimited, unpaused Queue skips this
                // block and pays nothing.
                await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
                // Capture the generation BEFORE the read so a concurrent operator change (which bumps it)
                // is detected when we go to publish the stamp below.
                var generation = Interlocked.Read(ref _queueConfigGeneration);
                await using (var limit = Cmd(
                    "SELECT max_concurrent, paused FROM backwave.queue_limits WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY') FOR UPDATE",
                    connection, transaction))
                {
                    limit.Parameters.Add(Str("queue", queue));
                    await using var reader = await limit.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                    {
                        configured = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                        paused = reader.GetInt32(1) != 0;
                    }
                }
                CacheQueueConfig(queue, configured, paused, generation);
            }
            if (paused)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue; // a Paused Queue yields nothing to Claim
            }
            if (configured is { } limitValue)
            {
                await using var leased = Cmd(
                    "SELECT count(*) FROM backwave.jobs WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY') AND state = 2",
                    connection, transaction);
                leased.Parameters.Add(Str("queue", queue));
                var leasedCount = await leased.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
                if (leasedCount is null or DBNull)
                {
                    throw Invariant.Halt(
                        InvariantTrigger.LeasedCountAggregateNull,
                        $"The leased-count aggregate for queue '{queue}' returned no value; COUNT(*) always returns one.");
                }
                slots = limitValue - Convert.ToInt32(leasedCount);
            }
            if (slots <= 0)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var take = Math.Min(maxJobs - claimed.Count, slots);

            // The single contended operation. Oracle forbids ROWNUM/FETCH together with FOR UPDATE in one
            // query level, and multi-row RETURNING is awkward, so this is a two-step lock-then-update: the
            // top-N candidate set is chosen in a ROWNUM-bounded inner subquery, then locked FOR UPDATE SKIP
            // LOCKED (the dialect's skip-locked) in the outer select, and finally leased by a plain UPDATE
            // over exactly those locked ids. All in one transaction, so a crash before commit un-leases them.
            var queueClaims = new List<JobRecord>();
            await using (var claim = Cmd(
                $"""
                SELECT {JobColumns} FROM backwave.jobs
                WHERE state = {(int)JobState.Scheduled} AND due_time <= :now AND job_id IN (
                    SELECT job_id FROM (
                        SELECT job_id FROM backwave.jobs
                        WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY') AND state = 0 AND due_time <= :now
                        ORDER BY due_time, sequence
                    ) WHERE ROWNUM <= :take
                )
                ORDER BY due_time, sequence
                FOR UPDATE SKIP LOCKED
                """,
                connection, transaction))
            {
                claim.Parameters.Add(Str("queue", queue));
                claim.Parameters.Add(Tstz("now", request.Now));
                claim.Parameters.Add(Int("take", take));
                // A claim of up to 32 rows keeps the page window. A larger claim gets a window of take rows, so it
                // does not need more fetch trips than the byte cap on one window makes necessary.
                var claimWindowRows = Math.Max(take, LobFetchWindowRows);
                await using var reader = await ExecuteLobReaderAsync(claim, options.Bounds.MaxPayloadBytes, claimWindowRows, cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    var job = ReadJob(reader);
                    // Oracle has no multi-row RETURNING, so the claim reads the row BEFORE it leases it and
                    // synthesizes the post-lease state in memory. SKIP LOCKED does not re-evaluate a row that
                    // changed after the statement snapshot: it skips the row, but only when the change touches
                    // a column this query level reads. This level selects every column but output, and output
                    // is only written together with a Success outcome's state, so a job that any write changed
                    // after the subquery picked it is skipped (the rule is measured on Oracle 21 and 23, not on
                    // 19c). The checks below guard any version that behaves otherwise. The
                    // reschedule race conformance fact and the Torture claim checks cover the invariant end to end.
                    if (job.State != JobState.Scheduled)
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.ClaimedRowNotEligible,
                            $"Claim locked job {job.JobId} in state {job.State}; the statement selects only state Scheduled.");
                    }
                    if (job.DueTime > request.Now)
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.ClaimedRowNotEligible,
                            $"Claim locked job {job.JobId} due {job.DueTime:O}; the statement selects only jobs due at {request.Now:O}.");
                    }
                    queueClaims.Add(job);
                }
            }

            if (queueClaims.Count > 0)
            {
                var expiry = request.Now + request.LeaseDuration;
                await using (var update = Cmd(
                    $"""
                    UPDATE backwave.jobs
                    SET state = 2, attempt = attempt + 1, lease_owner = :worker, lease_expiry = :expiry
                    WHERE job_id IN ({ParameterList("j", queueClaims.Count)})
                    """,
                    connection, transaction))
                {
                    update.Parameters.Add(Str("worker", request.WorkerId));
                    update.Parameters.Add(Tstz("expiry", expiry));
                    AddIdList(update, "j", [.. queueClaims.Select(j => j.JobId)]);
                    var leasedRows = await update.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                    if (leasedRows != queueClaims.Count)
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.UnexpectedAffectedRowCount,
                            $"The lease write affected {leasedRows} rows for {queueClaims.Count} ids this transaction already holds under FOR UPDATE.");
                    }
                }
                // The read saw the pre-lease row; reflect the lease in memory to match the committed state.
                queueClaims = [.. queueClaims.Select(j => j with
                {
                    State = JobState.Leased,
                    Attempt = j.Attempt + 1,
                    LeaseOwner = request.WorkerId,
                    LeaseExpiry = expiry,
                })];
            }

            // Crash after the lease write, before commit: rollback must un-lease every row.
            await FailpointAsync("claim", cancellationToken).ConfigureAwait(false);
            // Transition Log: one Leased entry per claimed job at its post-claim Attempt, in this same
            // transaction (atomic with the lease write).
            await RecordTransitionsBatchAsync(
                connection, transaction,
                [.. queueClaims.Select(j => (j.JobId, JobState.Leased, j.Attempt, (string?)null))],
                request.Now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            // The contract's per-Queue (DueTime, enqueue order) ordering is guaranteed here; never re-sort
            // across Queues - the Dispatch Policy's queue order is already final.
            claimed.AddRange(queueClaims.OrderBy(j => j.DueTime).ThenBy(j => j.Sequence));
        }

        // Tags hydrate in one batched round-trip - but only when tags are actually in use. Under the
        // no-tags configuration the job_tags table is empty, the gate skips the round-trip entirely, and
        // the claim hot path pays nothing. See TagsInUseAsync for the cheap presence signal.
        var tagged = claimed.Count == 0 || !await TagsInUseAsync(connection, cancellationToken).ConfigureAwait(false)
            ? claimed
            : await WithTagsAsync(connection, claimed, cancellationToken).ConfigureAwait(false);
        var nextDue = computeNextDue
            ? await NextDueAsync(connection, request, cancellationToken).ConfigureAwait(false)
            : null;
        return (tagged, nextDue);
    }

    // The earliest future instant a currently-empty claim could begin returning work through time alone,
    // for idle-poll backoff. Read on the connection the per-queue claims just committed on. A served,
    // non-paused queue that still holds a due-now Scheduled job reports Now; otherwise the earliest future
    // Scheduled due time across served, non-paused queues, or null when none is scheduled. Advisory only.
    private async ValueTask<DateTimeOffset?> NextDueAsync(
        OracleConnection connection, ClaimRequest request, CancellationToken cancellationToken)
    {
        if (request.Queues.Count == 0)
        {
            return null;
        }
        var queueParams = BinaryParameterList("q", request.Queues.Count);
        await using var cmd = Cmd(
            $"""
            SELECT j.due_time
            FROM backwave.jobs j
            LEFT JOIN backwave.queue_limits ql ON NLSSORT(ql.queue, 'NLS_SORT=BINARY') = NLSSORT(j.queue, 'NLS_SORT=BINARY')
            WHERE j.state = 0 AND NLSSORT(j.queue, 'NLS_SORT=BINARY') IN ({queueParams}) AND NVL(ql.paused, 0) = 0
            ORDER BY j.due_time
            FETCH FIRST 1 ROW ONLY
            """,
            connection);
        for (var i = 0; i < request.Queues.Count; i++)
        {
            cmd.Parameters.Add(Str($"q{i}", request.Queues[i]));
        }
        await using var reader = (OracleDataReader)await cmd.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            return null; // nothing scheduled in any served, non-paused queue
        }
        var earliest = ReadTstz(reader, 0);
        // Due now but withheld (concurrency limit or batch cap): clamp to Now so the poller does not back off.
        return earliest <= request.Now ? request.Now : earliest;
    }

    // Reports whether any Tag is in use, gating the post-commit hydration round-trip so the no-tags
    // configuration pays nothing. The signal latches true the first time a Tag is seen or written; while
    // false it runs one EXISTS probe at most once per TagsProbeRefreshMs. A Tag first written on ANOTHER
    // process is reflected within TagsProbeRefreshMs; a Tag written on THIS process latches at once.
    private async ValueTask<bool> TagsInUseAsync(OracleConnection connection, CancellationToken cancellationToken)
    {
        if (_tagsInUse)
        {
            return true;
        }
        var lastProbe = Interlocked.Read(ref _tagsProbeTicks);
        if (lastProbe != 0 && Environment.TickCount64 - lastProbe < TagsProbeRefreshMs)
        {
            return false; // recently probed empty - skip the round-trip
        }
        Interlocked.Exchange(ref _tagsProbeTicks, Environment.TickCount64);
        await using var probe = Cmd("SELECT 1 FROM backwave.job_tags FETCH FIRST 1 ROW ONLY", connection);
        var present = await probe.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
        if (present)
        {
            _tagsInUse = true;
        }
        return present;
    }

    // True when a claim recently observed this Queue unlimited AND unpaused under the CURRENT config
    // generation, so the queue_limits round-trip + row lock may be skipped. A stamp from a superseded
    // generation, an aged-out stamp, or no stamp all fall through to a fresh read.
    private bool IsCachedUnlimited(string queue)
        => _unlimitedQueues.TryGetValue(queue, out var stamp)
           && stamp.Generation == Interlocked.Read(ref _queueConfigGeneration)
           && Environment.TickCount64 - stamp.Ticks < QueueLimitRefreshMs;

    // Publishes an "unlimited, unpaused" stamp tagged with the generation observed before the read; a
    // limited or paused Queue is simply not stamped, so it keeps re-reading under lock. If an operator
    // change committed on THIS process since that generation was captured, the stamp is born stale and
    // IsCachedUnlimited ignores it - no removal, hence no removal race.
    private void CacheQueueConfig(string queue, int? configured, bool paused, long observedGeneration)
    {
        if (configured is null && !paused)
        {
            _unlimitedQueues[queue] = new QueueConfigStamp(observedGeneration, Environment.TickCount64);
        }
    }

    // An operator pause/resume or limit change on THIS process bumps the config generation, immediately
    // staling every unlimited stamp - including one an in-flight claim publishes afterward from the old
    // state - so the next claim re-reads the row under lock.
    private void InvalidateQueueConfig() => Interlocked.Increment(ref _queueConfigGeneration);

    // Best-effort serialization of claim-vs-config on the queue_limits row. An existing row is locked FOR
    // UPDATE so a claim and a concurrent limit/pause change serialize; while no row exists yet there is
    // nothing to lock, so the generation fence in the cache is the backstop. Drains the reader to release
    // the cursor while keeping the lock to end of transaction.
    private async Task AcquireQueueConfigLockAsync(
        OracleConnection connection, OracleTransaction transaction, string queue, CancellationToken cancellationToken)
    {
        // FOR UPDATE can only lock a row that exists, so a claim and a first-ever pause/limit on the same
        // queue would otherwise lock nothing and race. Materialize a per-queue anchor in the dedicated
        // queue_locks table (a concurrent insert loses the primary key and is a benign no-op) so both
        // paths converge on a single lockable row - without seeding a phantom into operator-owned
        // queue_limits, whose listing must show only queues an operator actually touched.
        await using (var ensure = Cmd(
            """
            INSERT INTO backwave.queue_locks (queue)
            SELECT :queue FROM dual
            WHERE NOT EXISTS (SELECT 1 FROM backwave.queue_locks WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY'))
            """,
            connection, transaction))
        {
            ensure.Parameters.Add(Str("queue", queue));
            try
            {
                await ensure.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OracleException exception) when (IsDuplicate(exception))
            {
                // Another party inserted the anchor first; the FOR UPDATE below locks their row.
            }
        }

        await using var applock = Cmd(
            "SELECT queue FROM backwave.queue_locks WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY') FOR UPDATE", connection, transaction);
        applock.Parameters.Add(Str("queue", queue));
        await using var reader = await applock.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        var anchored = false;
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            anchored = true;
        }
        if (!anchored)
        {
            throw Invariant.Halt(
                InvariantTrigger.QueueConfigLockNotAcquired,
                $"The queue-config anchor for '{queue}' returned no row, so FOR UPDATE locked nothing and the lock was never taken.");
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
        using var activity = OracleDiagnostics.StartStore(operation, JobsCollection);
        try
        {
            return await ReportOutcomeUntracedAsync(
                jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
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
        // Job Output rides the same fence but persists ONLY on a Success outcome and is independent of Job
        // History Policy. Over MaxOutputBytes it is REJECTED loudly, never truncated. The check precedes
        // any write, so an over-limit write leaves the store untouched (Effect-Once). On a fenced-out
        // outcome the SET clause never runs, so the buffered blob is discarded with the rest of the write.
        var writeOutput = outcome is JobOutcome.Success && output is not null;
        if (writeOutput && output!.Value.Length > options.Bounds.MaxOutputBytes)
        {
            throw new JobOutputTooLargeException(jobId, output.Value.Length, options.Bounds.MaxOutputBytes);
        }
        // The Tag delta is held to the same rule: an over-long key or value is REJECTED before any
        // write, never truncated.
        if (options.Bounds.FindOverLengthTag(addedTags) is { } overLength)
        {
            throw new JobTagTooLongException(jobId, overLength, options.Bounds.MaxTagKeyLength, options.Bounds.MaxTagValueLength);
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var (sql, configure, newStateValue) = outcome switch
        {
            JobOutcome.Success =>
                ("state = 3, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, terminal_at = :now"
                 + (writeOutput ? ", output = :output" : string.Empty),
                    (Action<OracleCommand>)(command =>
                    {
                        if (writeOutput)
                        {
                            command.Parameters.Add(Blob("output", output!.Value));
                        }
                    }), 3),
            // A Failure reads cancel_requested from the row it updates: with a cancel pending the job
            // ends Cancelled, whatever the Core asked for, and keeps its due_time and retry_cause.
            JobOutcome.Failure { NextDueTime: { } retryAt } =>
                ("state = CASE WHEN cancel_requested = 1 THEN 4 ELSE 0 END, " +
                 "due_time = CASE WHEN cancel_requested = 1 THEN due_time ELSE :retryAt END, " +
                 "retry_cause = CASE WHEN cancel_requested = 1 THEN retry_cause ELSE 1 END, " +
                 "terminal_at = CASE WHEN cancel_requested = 1 THEN :now ELSE terminal_at END, " +
                 "terminal_cause = CASE WHEN cancel_requested = 1 THEN TO_CLOB(:cancelCause) ELSE terminal_cause END, " +
                 "cancel_requested = 0, lease_owner = NULL, lease_expiry = NULL",
                    command =>
                    {
                        command.Parameters.Add(Tstz("retryAt", retryAt));
                        command.Parameters.Add(Clob("cancelCause", LeaseEnd.FailedWithACancel(attempt).Cause));
                    }, 0),
            JobOutcome.Failure failure =>
                ("state = CASE WHEN cancel_requested = 1 THEN 4 ELSE 5 END, " +
                 "terminal_cause = CASE WHEN cancel_requested = 1 THEN TO_CLOB(:cancelCause) ELSE TO_CLOB(:cause) END, " +
                 "cancel_requested = 0, lease_owner = NULL, lease_expiry = NULL, terminal_at = :now",
                    command =>
                    {
                        command.Parameters.Add(Clob("cause", failure.Error));
                        command.Parameters.Add(Clob("cancelCause", LeaseEnd.FailedWithACancel(attempt).Cause));
                    }, 5),
            JobOutcome.Cancelled cancelled =>
                ("state = 4, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, " +
                 "terminal_at = :now, terminal_cause = :cause",
                    command => command.Parameters.Add(Clob("cause", cancelled.Cause)), 4),
            JobOutcome.Unroutable unroutable =>
                ("state = 6, lease_owner = NULL, lease_expiry = NULL, cancel_requested = 0, terminal_at = :now, " +
                 "terminal_cause = :cause",
                    command => command.Parameters.Add(Clob("cause", unroutable.Reason)), 6),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Fenced UPDATE: the affected rowcount is the whole verdict - 0 means the (workerId, attempt,
        // live-lease) fence failed. Every outcome but a Failure knows its target state already; a Failure
        // hands back the state it wrote, on the same round trip.
        var written = outcome is JobOutcome.Failure ? OutLong("written") : null;
        await using var update = Cmd(
            $"""
            UPDATE backwave.jobs SET {sql}
            WHERE job_id = :id AND state = 2 AND NLSSORT(lease_owner, 'NLS_SORT=BINARY') = NLSSORT(:worker, 'NLS_SORT=BINARY') AND attempt = :attempt
              AND lease_expiry > :now{(written is null ? string.Empty : "\nRETURNING state INTO :written")}
            """,
            connection, transaction);
        update.Parameters.Add(Raw("id", jobId));
        update.Parameters.Add(Str("worker", workerId));
        update.Parameters.Add(Int("attempt", attempt));
        update.Parameters.Add(Tstz("now", now));
        configure(update);
        if (written is not null)
        {
            update.Parameters.Add(written);
        }

        if (await update.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return OutcomeResult.StaleLease; // the (workerId, attempt) fence
        }
        var newState = (JobState)(written is null ? newStateValue : ((OracleDecimal)written.Value).ToInt32());

        // Job Tags delta: the runtime Tags the handler buffered ride the SAME fenced transaction - applied
        // only because the fence held. Effect-Once; set semantics make re-adding an identical Tag a no-op.
        if (addedTags is { Count: > 0 })
        {
            await InsertTagsAsync(connection, transaction, [(jobId, addedTags)], cancellationToken)
                .ConfigureAwait(false);
        }

        // Transition Log: the resulting state at this Attempt, atomic with the outcome write. Failure
        // Detail rides only the failing transition; every other outcome records null.
        await RecordTransitionAsync(
            connection, transaction, jobId, newState, attempt, now, cancellationToken,
            failureDetail: outcome is JobOutcome.Failure ? failureDetail : null)
            .ConfigureAwait(false);

        if (newState.IsTerminal())
        {
            // Crash after the terminal write, before the latch cascade: rollback must leave the parent
            // non-terminal and every child latch un-decremented.
            await FailpointAsync("report-outcome", cancellationToken).ConfigureAwait(false);
            await ResolveChildLatchesAsync(connection, transaction, jobId, newState, now, cancellationToken)
                .ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return LeaseEnd.Answer(outcome, newState);
    }

    // ── §5.6b ReportOutcomes (batch) ─────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        using var activity = OracleDiagnostics.StartStore("report_outcomes", JobsCollection);
        try
        {
            return await ReportOutcomesUntracedAsync(batch, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<IReadOnlyList<OutcomeReportResult>> ReportOutcomesUntracedAsync(
        IReadOnlyList<OutcomeReport> batch, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // Empty batch applies nothing - no transaction needed.
        if (batch.Count == 0)
        {
            return [];
        }

        // Job Output: over MaxOutputBytes is REJECTED loudly, never truncated. The check spans the WHOLE
        // batch and precedes ANY write, so an over-limit row leaves the store untouched (Effect-Once).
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

        // The per-row target the fence applies if it holds. Success -> Succeeded (3, terminal now);
        // Failure with a retry instant -> Scheduled (0, due then, NOT terminal); Failure at the ceiling
        // -> Dead-Lettered (5); Cancelled -> 4; Unroutable -> Quarantined (6). The cause rides terminal
        // failures/cancel/unroutable; due rides retry.
        var count = batch.Count;
        var targets = new (int State, string? Cause, DateTimeOffset? Due, DateTimeOffset? TerminalAt)[count];
        for (var i = 0; i < count; i++)
        {
            targets[i] = batch[i].Outcome switch
            {
                JobOutcome.Success => (3, null, null, now),
                JobOutcome.Failure { NextDueTime: { } retryAt } => (0, null, retryAt, null),
                JobOutcome.Failure failure => (5, failure.Error, null, now),
                JobOutcome.Cancelled cancelled => (4, cancelled.Cause, null, now),
                JobOutcome.Unroutable unroutable => (6, unroutable.Reason, null, now),
                _ => throw new ArgumentOutOfRangeException(nameof(batch)),
            };
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Effect-Once, split into a read and a write that a row lock joins. Oracle hands back no per-row
        // verdict for a multi-row write - there is no OUTPUT, and RETURNING carries no set - so the fence
        // is READ first and applied second. That read is the one round trip this path ADDS; it replaces
        // one UPDATE per row.
        //
        // FOR UPDATE takes the row locks the per-row UPDATE took and holds them to commit, so state,
        // lease owner, attempt, and lease expiry cannot move between the verdict and the write. A lease
        // expiring concurrently either lands before this read, in which case the row does not come back
        // and the outcome reports StaleLease, or waits behind the lock until this transaction ends. The
        // batch-wide half of the fence - Leased, lease still live at :now - sits in the read's WHERE, so
        // a row that is already stale is never locked at all. The per-row half - worker and attempt -
        // is compared below against the values the locked row returned, because Oracle rejects FOR
        // UPDATE on any query that mentions JSON_TABLE (ORA-01786) and the two vary per row.
        //
        // Moving that per-row half out of the WHERE widens what this read locks. A job still leased to a
        // DIFFERENT worker satisfies the batch-wide half, so it is locked here and held to commit, where
        // the old per-row UPDATE matched no row and took no lock at all. The verdict below still refuses
        // the write, so the only cost is contention - but two nodes reporting overlapping batches can now
        // block each other, which is why the ids are sorted. A fixed order across nodes turns what would
        // be a deadlock into a wait.
        var ids = (IReadOnlyList<Guid>)[.. batch.Select(row => row.JobId).Distinct().Order()];
        var live = new Dictionary<Guid, (string? Owner, int Attempt, bool CancelRequested)>(ids.Count);
        await using (var fence = Cmd(
            $"""
            SELECT job_id, lease_owner, attempt, cancel_requested FROM backwave.jobs
            WHERE job_id IN ({ParameterList("j", ids.Count)}) AND state = 2 AND lease_expiry > :now
            FOR UPDATE
            """,
            connection, transaction))
        {
            AddIdList(fence, "j", ids);
            fence.Parameters.Add(Tstz("now", now));
            await using var reader = (OracleDataReader)await fence
                .ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                live[ReadGuid(reader, 0)] = (
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3) != 0);
            }
        }

        // The verdict, per batch row, against the locked values. A job named twice in one batch resolves
        // as the per-row loop resolved it: the FIRST matching row wins the write, and every row naming
        // that job is answered from the state that row wrote. A Failure row whose job has cancel_requested
        // set, read under the same lock, is written Cancelled, so the transition and the latch cascade below
        // see Cancelled too.
        var matched = new Dictionary<Guid, int>(ids.Count);
        var writes = new List<OutcomeRow>(ids.Count);
        for (var i = 0; i < count; i++)
        {
            var report = batch[i];
            if (!live.TryGetValue(report.JobId, out var leased)
                || !string.Equals(leased.Owner, report.WorkerId, StringComparison.Ordinal)
                || leased.Attempt != report.Attempt)
            {
                continue;
            }
            var target = leased.CancelRequested && report.Outcome is JobOutcome.Failure
                ? (State: 4, LeaseEnd.FailedWithACancel(report.Attempt).Cause, Due: null, TerminalAt: now)
                : targets[i];
            if (!matched.TryAdd(report.JobId, target.State))
            {
                continue;
            }
            writes.Add(new OutcomeRow(
                Convert.ToHexString(report.JobId.ToByteArray()), report.WorkerId, report.Attempt,
                target.State, target.Cause, Iso(target.Due), Iso(target.TerminalAt)));
        }

        // One set-based write over the matched rows. MERGE rather than an updatable join, because Oracle
        // cannot key-preserve a join to JSON_TABLE; the USING set carries each row's target state and
        // per-state columns. The fence is repeated in the WHEN MATCHED filter, so the database still
        // authorizes every write - the verdict above only decides what the caller is told. due_time
        // moves only for a retry row (COALESCE keeps it otherwise); cancel_requested clears on every row,
        // since the lease ends; terminal_at and terminal_cause carry per row and are null for a retry.
        // retry_cause records a handler-failure retry and is left alone on every terminal row.
        // Both instants travel as ISO text under an explicit format. A JSON_TABLE column declared
        // TIMESTAMP WITH TIME ZONE takes second precision 6 and rounds away the seventh digit, which is
        // a digit this store hands back; TO_TIMESTAMP_TZ over the text keeps all of them.
        if (writes.Count > 0)
        {
            await using var apply = Cmd(
                """
                MERGE INTO backwave.jobs j
                USING (SELECT HEXTORAW(d.job_hex) AS job_id, d.worker, d.attempt, d.state, d.cause,
                              TO_TIMESTAMP_TZ(d.due, :fmt) AS due,
                              TO_TIMESTAMP_TZ(d.terminal_at, :fmt) AS terminal_at
                       FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                                job_hex VARCHAR2(32) PATH '$.JobHex',
                                worker VARCHAR2(4000) PATH '$.WorkerId',
                                attempt NUMBER PATH '$.Attempt',
                                state NUMBER PATH '$.State',
                                cause CLOB PATH '$.Cause',
                                due VARCHAR2(40) PATH '$.Due',
                                terminal_at VARCHAR2(40) PATH '$.TerminalAt')) d) d
                ON (j.job_id = d.job_id)
                WHEN MATCHED THEN UPDATE SET
                    j.state = d.state,
                    j.lease_owner = NULL,
                    j.lease_expiry = NULL,
                    j.terminal_at = d.terminal_at,
                    j.terminal_cause = d.cause,
                    j.due_time = COALESCE(d.due, j.due_time),
                    j.cancel_requested = 0,
                    j.retry_cause = CASE WHEN d.state = 0 THEN 1 ELSE j.retry_cause END
                WHERE j.state = 2 AND NLSSORT(j.lease_owner, 'NLS_SORT=BINARY') = NLSSORT(d.worker, 'NLS_SORT=BINARY')
                  AND j.attempt = d.attempt
                  AND j.lease_expiry > :now
                """,
                connection, transaction);
            apply.Parameters.Add(Clob("payload", JsonSerializer.Serialize(writes)));
            apply.Parameters.Add(Str("fmt", IsoTimestampFormat));
            apply.Parameters.Add(Tstz("now", now));
            await apply.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // Output and Tag deltas land ONLY for matched rows. Output persists only on a Success outcome;
        // Tags union onto the job's existing tags (set semantics). Both ride this same fenced
        // transaction, and both cost one statement for the whole batch.
        //
        // Output cannot batch the way every other set-based write here does: a blob has no place in the
        // JSON payload - JSON carries no binary type, and HEXTORAW caps at 32767 bytes, below
        // MaxOutputBytes - so there is no set for a MERGE to read. Array binding is the other batching
        // mechanism the driver offers and it has no such limit: the ids and the blobs travel as two
        // parallel arrays, the driver sends them in ONE round trip, and the server runs the UPDATE once
        // per element. A job named twice in one batch keeps the per-row loop's outcome, because the
        // elements execute in array order and the last write wins either way.
        var outputIds = new List<Guid>();
        var outputBlobs = new List<ReadOnlyMemory<byte>>();
        var tagRows = new List<(Guid JobId, JobTags Tags)>();
        foreach (var row in batch)
        {
            if (!matched.ContainsKey(row.JobId))
            {
                continue;
            }
            if (row.Outcome is JobOutcome.Success && row.Output is { } blob)
            {
                outputIds.Add(row.JobId);
                outputBlobs.Add(blob);
            }
            if (row.AddedTags is { Count: > 0 } addedTags)
            {
                tagRows.Add((row.JobId, addedTags));
            }
        }
        if (outputIds.Count > 0)
        {
            await using var setOutput = Cmd(
                "UPDATE backwave.jobs SET output = :output WHERE job_id = :id", connection, transaction);
            setOutput.ArrayBindCount = outputIds.Count;
            setOutput.Parameters.Add(RawArray("id", outputIds));
            setOutput.Parameters.Add(BlobArray("output", outputBlobs));
            await setOutput.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await InsertTagsAsync(connection, transaction, tagRows, cancellationToken).ConfigureAwait(false);

        // Transition Log: one entry per matched row for its resulting state at this Attempt. Failure
        // Detail rides only a failing transition; every other outcome records null. Honors the history
        // policy (Off appends nothing), so the noop-drain hot path adds no transition statements.
        var transitionRows = new List<(Guid JobId, JobState State, int Attempt, string? FailureDetail)>(matched.Count);
        foreach (var row in batch)
        {
            if (matched.TryGetValue(row.JobId, out var newState))
            {
                transitionRows.Add((row.JobId, (JobState)newState, row.Attempt,
                    row.Outcome is JobOutcome.Failure ? row.FailureDetail : null));
            }
        }
        await RecordTransitionsBatchAsync(connection, transaction, transitionRows, now, cancellationToken)
            .ConfigureAwait(false);

        // First-level child-latch resolution for the matched TERMINAL ids only (a retry row gates nothing).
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
            // Crash after the terminal write, before the latch cascade: rollback must leave every parent
            // non-terminal and every child latch un-resolved. A separate statement so the failpoint seam
            // survives at BATCH granularity.
            await FailpointAsync("report-outcome", cancellationToken).ConfigureAwait(false);

            var parents = new List<Guid>();
            await using (var withChildren = Cmd(
                $"SELECT DISTINCT parent_id FROM backwave.job_parents WHERE parent_id IN ({ParameterList("p", terminalIds.Count)})",
                connection, transaction))
            {
                AddIdList(withChildren, "p", terminalIds);
                await using var reader = (OracleDataReader)await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(ReadGuid(reader, 0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else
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

        // One result per input row, in input order, keyed by job id: matched => the answer for the state it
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

    // The set-valued outcome row for the batched MERGE, serialized to JSON and unpacked by JSON_TABLE.
    // JobHex is the job id in the same byte order every other bind uses (Guid.ToByteArray), because JSON
    // has no RAW literal. Due and TerminalAt are round-trip ISO text, which the statement converts under
    // an explicit format rather than as a JSON timestamp.
    private sealed record OutcomeRow(
        string JobHex, string WorkerId, int Attempt, int State, string? Cause, string? Due, string? TerminalAt);

    // The Oracle picture for the round-trip ("O") format DateTimeOffset renders, normalized to UTC.
    private const string IsoTimestampFormat = "YYYY-MM-DD\"T\"HH24:MI:SS.FFTZH:TZM";

    private static string? Iso(DateTimeOffset? instant)
        => instant is { } value ? $"{value.ToUniversalTime():O}" : null;

    /// <summary>
    /// The latch, inside the same transaction as the terminal transition. Deleting the edge claims it:
    /// each parent-child edge resolves exactly once.
    /// </summary>
    private async Task ResolveChildLatchesAsync(
        OracleConnection connection, OracleTransaction transaction,
        Guid parentId, JobState parentState, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var work = new Stack<(Guid ParentId, JobState ParentState)>();
        work.Push((parentId, parentState));

        while (work.Count > 0)
        {
            var (currentParent, currentState) = work.Pop();

            // Oracle has no DELETE ... RETURNING for a row set, so read the edges then delete them. The
            // parent row is already locked by this transaction's terminal write, so no concurrent enqueue
            // can add an edge in between.
            var children = new List<Guid>();
            await using (var edges = Cmd(
                "SELECT child_id FROM backwave.job_parents WHERE parent_id = :parent", connection, transaction))
            {
                edges.Parameters.Add(Raw("parent", currentParent));
                await using var reader = (OracleDataReader)await edges.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    children.Add(ReadGuid(reader, 0));
                }
            }
            await using (var delete = Cmd(
                "DELETE FROM backwave.job_parents WHERE parent_id = :parent", connection, transaction))
            {
                delete.Parameters.Add(Raw("parent", currentParent));
                await delete.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }

            // Lock the child rows in a single deterministic id order - the same order the enqueue path
            // locks parent sets - so two transactions over overlapping rows can never deadlock.
            children.Sort();

            foreach (var childId in children)
            {
                int childState, remaining, mode, childAttempt;
                await using (var child = Cmd(
                    "SELECT state, parents_remaining, job_mode, attempt FROM backwave.jobs WHERE job_id = :id FOR UPDATE",
                    connection, transaction))
                {
                    child.Parameters.Add(Raw("id", childId));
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
                        SET state = 4, parents_remaining = 0, terminal_at = :now, terminal_cause = :cause
                        WHERE job_id = :id
                        """,
                        connection, transaction);
                    cancel.Parameters.Add(Raw("id", childId));
                    cancel.Parameters.Add(Tstz("now", now));
                    cancel.Parameters.Add(Clob("cause", ParentFailureCause(currentState)));
                    var cancelled = await cancel.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                    if (cancelled != 1)
                    {
                        throw Invariant.Halt(
                            InvariantTrigger.UnexpectedAffectedRowCount,
                            $"Cancelling gated child {childId} affected {cancelled} rows; the row is locked FOR UPDATE by this transaction, so exactly 1 is the only possible count.");
                    }
                    await RecordTransitionAsync(connection, transaction, childId, JobState.Cancelled, childAttempt, now, cancellationToken)
                        .ConfigureAwait(false);
                    work.Push((childId, JobState.Cancelled)); // cascade
                    continue;
                }

                await using var resolve = Cmd(
                    remaining - 1 > 0
                        ? "UPDATE backwave.jobs SET parents_remaining = parents_remaining - 1 WHERE job_id = :id"
                        : """
                          UPDATE backwave.jobs
                          SET state = 0, parents_remaining = 0,
                              due_time = CASE WHEN due_time > :now THEN due_time ELSE :now END
                          WHERE job_id = :id
                          """,
                    connection, transaction);
                resolve.Parameters.Add(Raw("id", childId));
                if (remaining - 1 <= 0)
                {
                    resolve.Parameters.Add(Tstz("now", now));
                }
                var resolved = await resolve.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                if (resolved != 1)
                {
                    throw Invariant.Halt(
                        InvariantTrigger.UnexpectedAffectedRowCount,
                        $"Resolving the latch on gated child {childId} affected {resolved} rows; the row is locked FOR UPDATE by this transaction, so exactly 1 is the only possible count.");
                }
                // Only the latch RELEASE (last parent terminal -> Scheduled) is a state change worth a
                // transition; a mere decrement keeps the child in AwaitingParent.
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

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Oracle returns no OUTPUT, so lock the still-live leases this worker holds, capture each job's
        // cancel_requested flag, then extend exactly those in one UPDATE. A job whose lease lapsed or was
        // stolen simply fails the fence and is reported not renewed.
        //
        // The requested set is every job the worker is executing and its pool has no ceiling, while a
        // bind list past 1,000 ids raises ORA-01795. JSON_TABLE cannot ride the lock read because
        // FOR UPDATE rejects it (ORA-01786), so the ids go through both statements in slices.
        var renewed = new Dictionary<Guid, bool>();
        foreach (var slice in jobIds.Chunk(MaxInListIds))
        {
            await using var select = Cmd(
                $"""
                SELECT job_id, cancel_requested FROM backwave.jobs
                WHERE job_id IN ({ParameterList("p", slice.Length)})
                  AND state = 2 AND NLSSORT(lease_owner, 'NLS_SORT=BINARY') = NLSSORT(:worker, 'NLS_SORT=BINARY') AND lease_expiry > :now
                FOR UPDATE
                """,
                connection, transaction);
            AddIdList(select, "p", slice);
            select.Parameters.Add(Str("worker", workerId));
            select.Parameters.Add(Tstz("now", now));
            await using var reader = (OracleDataReader)await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                renewed[ReadGuid(reader, 0)] = reader.GetInt32(1) != 0;
            }
        }

        foreach (var slice in renewed.Keys.Chunk(MaxInListIds))
        {
            await using var extend = Cmd(
                $"UPDATE backwave.jobs SET lease_expiry = :expiry WHERE job_id IN ({ParameterList("r", slice.Length)})",
                connection, transaction);
            extend.Parameters.Add(Tstz("expiry", now + leaseDuration));
            AddIdList(extend, "r", slice);
            await extend.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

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
        using var activity = OracleDiagnostics.StartStore("expire_leases", JobsCollection);
        try
        {
            return await ExpireLeasesUntracedAsync(now, maxJobs, queues, disposition, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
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
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // FOR UPDATE SKIP LOCKED makes concurrent sweeps dispose disjoint sets: exactly-once disposal.
        // Scoped to the caller's served Queues so each group applies its own policy. Oracle forbids
        // ROWNUM together with FOR UPDATE at one query level, so the top-N candidate set is bounded in an
        // inner subquery and locked in the outer select. The outer WHERE repeats the lease predicates so
        // that SKIP LOCKED skips a row whose state or lease_expiry changed after the statement snapshot.
        var queueParams = BinaryParameterList("q", queues.Count);
        var expired = new List<(Guid JobId, int Attempt, bool CancelRequested)>();
        await using (var select = Cmd(
            $"""
            SELECT job_id, attempt, cancel_requested FROM backwave.jobs
            WHERE state = {(int)JobState.Leased} AND lease_expiry <= :now AND job_id IN (
                SELECT job_id FROM (
                    SELECT job_id FROM backwave.jobs
                    WHERE state = 2 AND lease_expiry <= :now AND NLSSORT(queue, 'NLS_SORT=BINARY') IN ({queueParams})
                    ORDER BY lease_expiry
                ) WHERE ROWNUM <= :max
            )
            ORDER BY lease_expiry
            FOR UPDATE SKIP LOCKED
            """,
            connection, transaction))
        {
            select.Parameters.Add(Tstz("now", now));
            select.Parameters.Add(Int("max", maxJobs));
            for (var i = 0; i < queues.Count; i++)
            {
                select.Parameters.Add(Str($"q{i}", queues[i]));
            }
            await using var reader = (OracleDataReader)await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                expired.Add((ReadGuid(reader, 0), reader.GetInt32(1), reader.GetInt32(2) != 0));
            }
        }

        // Partition by the disposition (pure data): retry at a backoff instant, or end the job,
        // Cancelled when a cancel is pending and Dead-Lettered at the ceiling.
        //
        // Transition Log: one entry per expired job for its resulting state - Scheduled, Cancelled, or
        // DeadLettered - at its post-claim Attempt, atomic with the disposition writes. Batched, so a
        // wide sweep does not undo the two statements below with one insert per job.
        //
        // Recorded before the latch cascade below, so the expired parent's own entry takes a
        // lower observer_log_position than the entries that cascade cancels its gated children.
        // Parent before child is the order every other store hands a reader, and an Observer walks
        // by position, so the adapter it runs against must not decide what it sees happen first.
        // The move is free: the expired set is Leased and the cascade touches only AwaitingParent
        // children, so the two never name the same job and no per-job ordinal shifts.
        var retries = new List<(Guid JobId, DateTimeOffset Due)>();
        var ended = new List<(Guid JobId, JobState State, string Cause)>();
        var transitions = new List<(Guid JobId, JobState State, int Attempt, string? FailureDetail)>(expired.Count);
        foreach (var (jobId, attempt, cancelRequested) in expired)
        {
            switch (LeaseEnd.Expire(attempt, cancelRequested, now, disposition))
            {
                case LeaseEnd.Retry retry:
                    retries.Add((jobId, retry.DueTime));
                    transitions.Add((jobId, JobState.Scheduled, attempt, null));
                    break;
                case LeaseEnd.End end:
                    ended.Add((jobId, end.State, end.Cause));
                    transitions.Add((jobId, end.State, attempt, null));
                    break;
            }
        }
        await RecordTransitionsBatchAsync(connection, transaction, transitions, now, cancellationToken)
            .ConfigureAwait(false);

        // One set-based write per disposition, whatever maxJobs is. Oracle has no VALUES table
        // constructor, so the set arrives as a JSON payload and JSON_TABLE unpacks it - the same shape the
        // outcome write uses, and for the same reason: a sweep of 500 expired leases is 500 round trips as
        // a per-row loop and two as this. Every row here is already locked by the FOR UPDATE SKIP LOCKED
        // above and the ids are distinct, so the MERGE needs no fence of its own. The due instant travels
        // as ISO text under an explicit format, because a JSON_TABLE column declared TIMESTAMP WITH TIME
        // ZONE rounds away the seventh fractional digit that this store hands back.
        if (retries.Count > 0)
        {
            await using var reschedule = Cmd(
                """
                MERGE INTO backwave.jobs j
                USING (SELECT HEXTORAW(d.job_hex) AS job_id, TO_TIMESTAMP_TZ(d.due, :fmt) AS due
                       FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                                job_hex VARCHAR2(32) PATH '$.JobHex',
                                due VARCHAR2(40) PATH '$.Due')) d) d
                ON (j.job_id = d.job_id)
                WHEN MATCHED THEN UPDATE SET
                    j.state = 0, j.due_time = d.due, j.lease_owner = NULL, j.lease_expiry = NULL, j.retry_cause = 2
                """,
                connection, transaction);
            reschedule.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                retries.Select(r => new RescheduleRow(Convert.ToHexString(r.JobId.ToByteArray()), Iso(r.Due))))));
            reschedule.Parameters.Add(Str("fmt", IsoTimestampFormat));
            await reschedule.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ended.Count > 0)
        {
            await using (var end = Cmd(
                """
                MERGE INTO backwave.jobs j
                USING (SELECT HEXTORAW(d.job_hex) AS job_id, d.state, d.cause
                       FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                                job_hex VARCHAR2(32) PATH '$.JobHex',
                                state NUMBER(10) PATH '$.State',
                                cause CLOB PATH '$.Cause')) d) d
                ON (j.job_id = d.job_id)
                WHEN MATCHED THEN UPDATE SET
                    j.state = d.state, j.lease_owner = NULL, j.lease_expiry = NULL, j.cancel_requested = 0,
                    j.terminal_at = :now, j.terminal_cause = d.cause
                """,
                connection, transaction))
            {
                end.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                    ended.Select(e => new EndRow(Convert.ToHexString(e.JobId.ToByteArray()), (int)e.State, e.Cause)))));
                end.Parameters.Add(Tstz("now", now));
                await end.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }

            // Crash after the terminal write, before the latch cascade: rollback must leave the parent
            // leased and every child latch un-resolved.
            await FailpointAsync("lease-expiry", cancellationToken).ConfigureAwait(false);

            // Latch resolution touches only ended jobs that actually parent a Dependency - one lookup
            // for the whole set, then cascade just those. The common no-children sweep adds zero
            // per-job statements. The set rides JSON_TABLE, as the writes above do: the sweep takes up
            // to the group's MaxClaimBatch rows, which nothing caps, and a bind list raises ORA-01795
            // past 1000.
            var parents = new List<Guid>();
            await using (var withChildren = Cmd(
                """
                SELECT DISTINCT p.parent_id FROM backwave.job_parents p
                JOIN JSON_TABLE(:payload, '$[*]' COLUMNS (
                         job_hex VARCHAR2(32) PATH '$.JobHex')) d
                  ON p.parent_id = HEXTORAW(d.job_hex)
                """,
                connection, transaction))
            {
                withChildren.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                    ended.Select(e => new IdRow(Convert.ToHexString(e.JobId.ToByteArray()))))));
                await using var reader = (OracleDataReader)await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(ReadGuid(reader, 0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else
            foreach (var parentId in parents)
            {
                var parentState = ended.Find(e => e.JobId == parentId).State;
                await ResolveChildLatchesAsync(connection, transaction, parentId, parentState, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return expired.Count;
    }

    /// <inheritdoc/>
    public async ValueTask<int> RelinquishLeasesAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        using var activity = OracleDiagnostics.StartStore("relinquish_leases", JobsCollection);
        try
        {
            return await RelinquishLeasesUntracedAsync(workerId, now, disposition, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            OracleDiagnostics.RecordStoreFault(activity, exception, IsTransientStoreFault(exception));
            throw;
        }
    }

    private async ValueTask<int> RelinquishLeasesUntracedAsync(
        string workerId, DateTimeOffset now, RetryDisposition disposition,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Fenced on the lease itself: only rows this worker still holds, still Leased, so a job that
        // already reported an outcome is never revived.
        var held = new List<(Guid JobId, int Attempt, bool CancelRequested)>();
        await using (var select = Cmd(
            $"""
            SELECT job_id, attempt, cancel_requested FROM backwave.jobs
            WHERE state = {(int)JobState.Leased} AND NLSSORT(lease_owner, 'NLS_SORT=BINARY') = NLSSORT(:owner, 'NLS_SORT=BINARY')
            ORDER BY job_id
            FOR UPDATE
            """,
            connection, transaction))
        {
            select.Parameters.Add(Str("owner", workerId));
            await using var reader = (OracleDataReader)await select.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                held.Add((ReadGuid(reader, 0), reader.GetInt32(1), reader.GetInt32(2) != 0));
            }
        }

        if (held.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // The claim already counted the Attempt, so the hand-back leaves it alone: a clean stop skips
        // the backoff but not the ceiling, and ends the job Cancelled when a cancel is pending.
        //
        // Transition Log: one entry per relinquished job for its resulting state, at its unchanged
        // Attempt, atomic with the state writes. Built in this same pass, because the ceiling is the
        // policy's answer and asking it twice for one job invites two answers.
        var ready = new List<Guid>();
        var ended = new List<(Guid JobId, JobState State, string Cause)>();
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
                    ended.Add((jobId, end.State, end.Cause));
                    transitions.Add((jobId, end.State, attempt, null));
                    break;
            }
        }

        // Recorded before the latch cascade below, so the relinquished parent's own entry takes
        // a lower observer_log_position than the entries that cascade cancels its gated children.
        // Parent before child is the order every other store hands a reader, and an Observer walks by
        // position, so the adapter it runs against must not decide what it sees happen first. The move
        // is free: the held set is Leased and the cascade touches only AwaitingParent children, so the
        // two never name the same job and no per-job ordinal shifts.
        //
        // The entries go in batched, for the same reason the expiry path batches.
        await RecordTransitionsBatchAsync(connection, transaction, transitions, now, cancellationToken)
            .ConfigureAwait(false);

        // One set-based write per branch, whatever the hand-back size, through the same JSON_TABLE shape
        // the expiry path uses. Every row is already locked by the FOR UPDATE above and the ids are
        // distinct, so the MERGE needs no fence of its own.
        if (ready.Count > 0)
        {
            // Every relinquished job comes back due at the same instant, so the ready set carries no
            // per-row payload.
            await using var restore = Cmd(
                $"""
                MERGE INTO backwave.jobs j
                USING (SELECT HEXTORAW(d.job_hex) AS job_id
                       FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                                job_hex VARCHAR2(32) PATH '$.JobHex')) d) d
                ON (j.job_id = d.job_id)
                WHEN MATCHED THEN UPDATE SET
                    j.state = {(int)JobState.Scheduled}, j.due_time = :now,
                    j.lease_owner = NULL, j.lease_expiry = NULL
                """,
                connection, transaction);
            restore.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                ready.Select(id => new IdRow(Convert.ToHexString(id.ToByteArray()))))));
            restore.Parameters.Add(Tstz("now", now));
            await restore.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ended.Count > 0)
        {
            await using (var end = Cmd(
                """
                MERGE INTO backwave.jobs j
                USING (SELECT HEXTORAW(d.job_hex) AS job_id, d.state, d.cause
                       FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                                job_hex VARCHAR2(32) PATH '$.JobHex',
                                state NUMBER(10) PATH '$.State',
                                cause CLOB PATH '$.Cause')) d) d
                ON (j.job_id = d.job_id)
                WHEN MATCHED THEN UPDATE SET
                    j.state = d.state, j.lease_owner = NULL, j.lease_expiry = NULL, j.cancel_requested = 0,
                    j.terminal_at = :now, j.terminal_cause = d.cause
                """,
                connection, transaction))
            {
                end.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                    ended.Select(e => new EndRow(Convert.ToHexString(e.JobId.ToByteArray()), (int)e.State, e.Cause)))));
                end.Parameters.Add(Tstz("now", now));
                await end.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }

            // Crash after the terminal write, before the latch cascade: rollback must leave the worker
            // holding every lease it started with and every child latch un-resolved.
            await FailpointAsync("lease-relinquish", cancellationToken).ConfigureAwait(false);

            // Latch resolution touches only ended jobs that actually parent a Dependency, exactly as the
            // expiry path does. The set rides the same JSON_TABLE shape the writes above use,
            // because a clean stop hands back every lease the worker holds and that count has no cap -
            // a bind list would raise ORA-01795 past 1000 and lapse the whole hand-back to the sweep.
            var endedIds = ended.Select(e => e.JobId).ToList();
            var parents = new List<Guid>();
            await using (var withChildren = Cmd(
                """
                SELECT DISTINCT p.parent_id FROM backwave.job_parents p
                JOIN JSON_TABLE(:payload, '$[*]' COLUMNS (
                         job_hex VARCHAR2(32) PATH '$.JobHex')) d
                  ON p.parent_id = HEXTORAW(d.job_hex)
                """,
                connection, transaction))
            {
                withChildren.Parameters.Add(Clob("payload", JsonSerializer.Serialize(
                    endedIds.Select(id => new IdRow(Convert.ToHexString(id.ToByteArray()))))));
                await using var reader = (OracleDataReader)await withChildren.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    parents.Add(ReadGuid(reader, 0));
                }
            }
            parents.Sort(); // deterministic lock order, as everywhere else
            foreach (var parentId in parents)
            {
                var parentState = ended.Find(e => e.JobId == parentId).State;
                await ResolveChildLatchesAsync(connection, transaction, parentId, parentState, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return held.Count;
    }

    // ── §5.8 Cancel ─────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<CancelResult> CancelJobAsync(
        Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var result = await CancelCoreAsync(connection, transaction, jobId, actor, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<CancelResult> CancelCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid jobId, string actor, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        int state, attempt;
        await using (var current = Cmd(
            "SELECT state, attempt FROM backwave.jobs WHERE job_id = :id FOR UPDATE", connection, transaction))
        {
            current.Parameters.Add(Raw("id", jobId));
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
                    "UPDATE backwave.jobs SET state = 4, terminal_at = :now, terminal_cause = :actor WHERE job_id = :id",
                    connection, transaction))
                {
                    cancel.Parameters.Add(Raw("id", jobId));
                    cancel.Parameters.Add(Tstz("now", now));
                    cancel.Parameters.Add(Clob("actor", actor));
                    await cancel.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                // Transition Log: the immediate Cancelled state, atomic with the cancel.
                await RecordTransitionAsync(connection, transaction, jobId, JobState.Cancelled, attempt, now, cancellationToken)
                    .ConfigureAwait(false);
                await ResolveChildLatchesAsync(connection, transaction, jobId, JobState.Cancelled, now, cancellationToken)
                    .ConfigureAwait(false);
                await AppendAuditAsync(connection, transaction, actor, OperatorAction.Cancel, jobId.ToString(), now, cancellationToken)
                    .ConfigureAwait(false);
                return CancelResult.CancelledImmediately;

            case JobState.Leased:
                await using (var request = Cmd(
                    "UPDATE backwave.jobs SET cancel_requested = 1 WHERE job_id = :id", connection, transaction))
                {
                    request.Parameters.Add(Raw("id", jobId));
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
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Only Dead-Lettered (5) or Quarantined (6) recover; the state guard rejects anything else without
        // effect. Attempt resets to 0, due now.
        await using var update = Cmd(
            """
            UPDATE backwave.jobs
            SET state = 0, attempt = 0, due_time = :now, lease_owner = NULL, lease_expiry = NULL,
                cancel_requested = 0, terminal_at = NULL, terminal_cause = NULL, retry_cause = NULL
            WHERE job_id = :id AND state IN (5, 6)
            """,
            connection, transaction);
        update.Parameters.Add(Raw("id", jobId));
        update.Parameters.Add(Tstz("now", now));
        if (await update.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequeueResult.NotRequeueable;
        }

        // Transition Log: back to Scheduled at Attempt 0 (the requeue resets the budget).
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
        System.Data.Common.DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        return await InWriteTransactionAsync(
                transaction, "reschedule_write",
                async (connection, writing) =>
                    (await RescheduleCoreAsync(connection, writing, jobId, dueTime, actor, now, cancellationToken).ConfigureAwait(false), true),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<RescheduleResult> RescheduleCoreAsync(
        OracleConnection connection, OracleTransaction transaction, Guid jobId, DateTimeOffset dueTime,
        string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Only a waiting job (Scheduled 0, AwaitingParent 1) moves; the state guard rejects anything
        // else without effect. A claim holding the row makes this wait; Oracle then re-runs the
        // statement against the committed row, which is Leased, so it moves nothing. RETURNING sees only
        // the new row below 23ai, so one block locks the row and reads the due time the move replaces,
        // then moves it: still one round trip.
        var moved = OutLong("moved");
        var from = new OracleParameter("from_due", OracleDbType.TimeStampTZ) { Direction = ParameterDirection.Output };
        var state = OutLong("state");
        var queue = new OracleParameter("queue", OracleDbType.Varchar2, 450) { Direction = ParameterDirection.Output };
        await using (var update = Cmd(
            """
            BEGIN
                SELECT due_time INTO :from_due FROM backwave.jobs
                WHERE job_id = :id AND state IN (0, 1)
                FOR UPDATE;
                UPDATE backwave.jobs SET due_time = :due
                WHERE job_id = :id
                RETURNING state, queue INTO :state, :queue;
                :moved := 1;
            EXCEPTION
                WHEN NO_DATA_FOUND THEN
                    :moved := 0;
            END;
            """,
            connection, transaction))
        {
            update.Parameters.Add(Tstz("due", dueTime));
            update.Parameters.Add(Raw("id", jobId));
            update.Parameters.Add(moved);
            update.Parameters.Add(from);
            update.Parameters.Add(state);
            update.Parameters.Add(queue);
            await update.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            if (((OracleDecimal)moved.Value).ToInt32() == 0)
            {
                return RescheduleResult.NotReschedulable;
            }
        }

        // The state does not change, so no Transition Log entry; the audit record is the history.
        var replaced = (OracleTimeStampTZ)from.Value;
        await AppendAuditAsync(
                connection, transaction, actor, OperatorAction.Reschedule, jobId.ToString(), now,
                new RescheduleAuditDetail(new DateTimeOffset(replaced.Value, replaced.GetTimeZoneOffset()), dueTime),
                cancellationToken)
            .ConfigureAwait(false);
        if ((JobState)((OracleDecimal)state.Value).ToInt32() == JobState.Scheduled && dueTime <= now)
        {
            // Wake-Up Hint (§8): the job is due now, the same as a due enqueue. DBMS_ALERT.SIGNAL is
            // transactional, so it fires on commit, including the caller's own, or never.
            await PublishHintAsync(connection, transaction, queue.Value.ToString()!, cancellationToken).ConfigureAwait(false);
        }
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
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        // Best-effort serialization against an in-flight claim's first-config read: take the same row
        // lock the claim read path takes. Released at commit.
        await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        await using (var upsert = Cmd(
            """
            MERGE INTO backwave.queue_limits t
            USING (SELECT :queue AS queue FROM dual) s ON (NLSSORT(t.queue, 'NLS_SORT=BINARY') = NLSSORT(s.queue, 'NLS_SORT=BINARY'))
            WHEN MATCHED THEN UPDATE SET paused = :paused
            WHEN NOT MATCHED THEN INSERT (queue, paused) VALUES (:queue, :paused)
            """,
            connection, transaction))
        {
            upsert.Parameters.Add(Str("queue", queue));
            upsert.Parameters.Add(Int("paused", paused ? 1 : 0));
            await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await AppendAuditAsync(connection, transaction, actor, action, queue, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        InvalidateQueueConfig(); // pause/resume on this process is honored on the next claim
    }

    /// <inheritdoc/>
    public async ValueTask<TriggerScheduleResult> TriggerScheduleNowAsync(
        string scheduleId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        (string WireName, byte[] Payload, string Queue)? schedule = null;
        await using (var select = Cmd(
            "SELECT wire_name, payload, queue FROM backwave.schedules WHERE NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')", connection, transaction))
        {
            select.Parameters.Add(Str("id", scheduleId));
            await using var reader = await ExecuteLobReaderAsync(select, options.Bounds.MaxPayloadBytes, SingleRow, cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                schedule = (reader.GetString(0), ReadBytes(reader, 1), reader.GetString(2));
            }
        }
        if (schedule is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TriggerScheduleResult.ScheduleNotFound;
        }

        // One instance due now; the Cursor is never touched, so future ticks are unaffected. The id is
        // deterministic per (schedule, instant), so a retried trigger collapses.
        var mintedId = JobIds.ForMintedTick(scheduleId, now);
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.jobs (job_id, wire_name, payload, queue, state, due_time, schedule_id)
            SELECT :id, :wire, :payload, :queue, 0, :due, :scheduleId FROM dual
            WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = :id)
            """,
            connection, transaction))
        {
            insert.Parameters.Add(Raw("id", mintedId));
            insert.Parameters.Add(Str("wire", schedule.Value.WireName));
            insert.Parameters.Add(Blob("payload", schedule.Value.Payload));
            insert.Parameters.Add(Str("queue", schedule.Value.Queue));
            insert.Parameters.Add(Tstz("due", now));
            insert.Parameters.Add(Str("scheduleId", scheduleId));
            if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                // Transition Log: the minted instance's first Scheduled state, at Attempt 0.
                await RecordTransitionAsync(connection, transaction, mintedId,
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
            "SELECT actor, action, target, recorded_at, detail FROM backwave.operator_audit WHERE NLSSORT(target, 'NLS_SORT=BINARY') = NLSSORT(:target, 'NLS_SORT=BINARY') ORDER BY sequence",
            connection);
        command.Parameters.Add(Str("target", target));

        var records = new List<OperatorAuditRecord>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var action = (OperatorAction)reader.GetInt32(1);
            records.Add(new OperatorAuditRecord(reader.GetString(0), action, reader.GetString(2), ReadTstz(reader, 3))
            {
                Detail = OperatorAuditDetailCodec.Decode(action, target, reader.IsDBNull(4) ? null : reader.GetString(4)),
            });
        }
        return records;
    }

    // Appends one Operator audit record inside the action's transaction.
    private Task AppendAuditAsync(
        OracleConnection connection, OracleTransaction transaction, string actor, OperatorAction action,
        string target, DateTimeOffset now, CancellationToken cancellationToken)
        => AppendAuditAsync(connection, transaction, actor, action, target, now, detail: null, cancellationToken);

    private async Task AppendAuditAsync(
        OracleConnection connection, OracleTransaction transaction, string actor, OperatorAction action,
        string target, DateTimeOffset now, OperatorAuditDetail? detail, CancellationToken cancellationToken)
    {
        await using var audit = Cmd(
            """
            INSERT INTO backwave.operator_audit (actor, action, target, recorded_at, detail)
            VALUES (:actor, :action, :target, :now, :detail)
            """,
            connection, transaction);
        audit.Parameters.Add(Str("actor", actor));
        audit.Parameters.Add(Int("action", (int)action));
        audit.Parameters.Add(Str("target", target));
        audit.Parameters.Add(Tstz("now", now));
        audit.Parameters.Add(StrN("detail", OperatorAuditDetailCodec.Encode(detail)));
        await audit.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The ordinal a recorder reports when it wrote nothing - the Job History Policy suppressed the row,
    // or the batch read back no maximum at all. Below every real ordinal and below every cap, so a
    // caller's "did anything reach the cap?" test reads false without a special case.
    private const long NoTransitionRecorded = -1;

    // Appends one Transition Log entry for a job's resulting state, inside the SAME transaction as the
    // state change it records - a crash leaves neither or both. The ordinal is the per-job max + 1 (a
    // scalar sub-select against the same table), so it climbs even as oldest rows age out. The trailing
    // bounded delete enforces MaxTransitionsPerJob, and runs only when this entry put the cap in play.
    // `now` is always the caller's clock. `failureDetail` is the Shell-captured exception text, written
    // only on a failing transition and clamped to MaxFailureDetailBytes; null on every other transition.
    private async Task RecordTransitionAsync(
        OracleConnection connection, OracleTransaction transaction, Guid jobId, JobState state,
        int attempt, DateTimeOffset now, CancellationToken cancellationToken, string? failureDetail = null)
    {
        var ordinal = await AppendTransitionAsync(
            connection, transaction, jobId, state, attempt, now, cancellationToken, failureDetail).ConfigureAwait(false);

        // Per-job-life cap: skip the DELETE entirely unless the entry just written reached the cap. Under
        // the cap the delete can only be a no-op - its bound is MAX(ordinal) - cap, which is negative
        // while the newest ordinal is below the cap, and no ordinal is negative - so a job nowhere near
        // MaxTransitionsPerJob pays no round trip for it.
        if (ordinal < options.Bounds.MaxTransitionsPerJob)
        {
            return;
        }
        await using var prune = Cmd(
            """
            DELETE FROM backwave.job_transitions
            WHERE job_id = :id AND ordinal <= (
                SELECT MAX(ordinal) FROM backwave.job_transitions WHERE job_id = :id
            ) - :cap
            """,
            connection, transaction);
        prune.Parameters.Add(Raw("id", jobId));
        prune.Parameters.Add(Int("cap", options.Bounds.MaxTransitionsPerJob));
        await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // Appends a BATCH of Transition Log entries in ONE set-based INSERT - the per-row recorder amortized
    // for the claim, batched-report, and lease-sweep paths. JSON_TABLE unpacks the payload into a set,
    // exactly as the SQL Server adapter uses OPENJSON; a job id travels as its ToByteArray hex, because
    // JSON carries no RAW, and HEXTORAW turns it back. Each entry's ordinal is still the per-job
    // MAX(ordinal)+1: a correlated scalar sub-query supplies the job's current max (read consistency keeps
    // this statement's own rows out of it), and ROW_NUMBER over the payload order adds one per repeat, so a
    // job appearing twice in one batch gets two consecutive ordinals rather than one duplicate. The whole
    // insert rides the caller's transaction, so it stays atomic with the lease/outcome write.
    //
    // Oracle rejects RETURNING on an INSERT ... SELECT, so the highest ordinal the batch assigned comes
    // back on a following read: after the insert, every job in the batch has its new entry as its own
    // maximum, so one MAX over the batch's ids IS that number. It buys the prune skip - a batch where no
    // job reached the cap, the common shape since most jobs live two transitions, issues no DELETE at all.
    // When one did reach it, a single set-based DELETE covers the whole batch; its correlated MAX no-ops
    // for the jobs still under the cap. Honors the history policy (Off writes nothing).
    private async Task RecordTransitionsBatchAsync(
        OracleConnection connection, OracleTransaction transaction,
        IReadOnlyList<(Guid JobId, JobState State, int Attempt, string? FailureDetail)> rows,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rows.Count == 0 || _historyPolicy == JobHistoryPolicy.Off)
        {
            return;
        }

        // One row costs LESS through the single-row recorder: it gets its ordinal back on the insert's own
        // RETURNING, where the batch form has to read MAX(ordinal) afterwards because Oracle rejects
        // RETURNING on an INSERT ... SELECT. At a batch of one there is no second row to amortize that read
        // over, so the batch form would be a round trip worse than the code it replaced. A batch of one is
        // not a corner case either - the driver flushes outcomes as soon as its executing set empties, so
        // it is the ordinary shape for a lightly loaded worker.
        if (rows.Count == 1)
        {
            var (jobId, state, attempt, detail) = rows[0];
            await RecordTransitionAsync(
                connection, transaction, jobId, state, attempt, now, cancellationToken, detail).ConfigureAwait(false);
            return;
        }

        var payloadRows = new TransitionRow[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            // Transitions records the row but never the detail; the full rung clamps and keeps it.
            var detail = _historyPolicy == JobHistoryPolicy.Transitions
                ? null
                : options.Bounds.ClampFailureDetail(rows[i].FailureDetail);
            payloadRows[i] = new TransitionRow(
                Convert.ToHexString(rows[i].JobId.ToByteArray()), (int)rows[i].State, rows[i].Attempt, detail);
        }
        var payload = JsonSerializer.Serialize(payloadRows);

        // position reads its DEFAULT from a sequence, one draw per row as the row is inserted, so the
        // row order decides the Positions an Observer walks. ORDER BY the payload order states that
        // order outright instead of leaving it to fall out of the window function's own sort.
        await using (var insert = Cmd(
            """
            INSERT INTO backwave.job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail)
            SELECT HEXTORAW(d.job_hex),
                   COALESCE((SELECT MAX(t.ordinal) FROM backwave.job_transitions t
                             WHERE t.job_id = HEXTORAW(d.job_hex)), -1)
                     + ROW_NUMBER() OVER (PARTITION BY d.job_hex ORDER BY d.seq),
                   :now, d.state, d.attempt, d.detail
            FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                     seq FOR ORDINALITY,
                     job_hex VARCHAR2(32) PATH '$.JobHex',
                     state NUMBER PATH '$.State',
                     attempt NUMBER PATH '$.Attempt',
                     detail CLOB PATH '$.Detail')) d
            ORDER BY d.seq
            """,
            connection, transaction))
        {
            insert.Parameters.Add(Clob("payload", payload));
            insert.Parameters.Add(Tstz("now", now));
            await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // Distinct, because a batch may name one job more than once and both statements below want the
        // job once. The same bind lists serve the read and the prune. A shutdown hand-back records every
        // job the worker held, and its pool has no ceiling, so the ids go through both in slices under
        // the IN-list limit; a batch of 1,000 or fewer is one slice, as before.
        var slices = rows.Select(row => row.JobId).Distinct().Chunk(MaxInListIds).ToArray();
        var maxNewOrdinal = NoTransitionRecorded;
        foreach (var slice in slices)
        {
            await using var highest = Cmd(
                $"SELECT MAX(ordinal) FROM backwave.job_transitions WHERE job_id IN ({ParameterList("j", slice.Length)})",
                connection, transaction);
            AddIdList(highest, "j", slice);
            var value = await highest.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
            maxNewOrdinal = Math.Max(maxNewOrdinal, value is null or DBNull ? NoTransitionRecorded : Convert.ToInt64(value));
        }

        // Per-job-life cap: skip the DELETE entirely unless some job's new ordinal reached the cap. Under
        // the cap the delete can only be a no-op - its bound is MAX(ordinal) - cap, which is negative while
        // the newest ordinal is below the cap, and no ordinal is negative.
        if (maxNewOrdinal < options.Bounds.MaxTransitionsPerJob)
        {
            return;
        }
        foreach (var slice in slices)
        {
            await using var prune = Cmd(
                $"""
                DELETE FROM backwave.job_transitions jt
                WHERE jt.job_id IN ({ParameterList("j", slice.Length)})
                  AND jt.ordinal <= (
                      SELECT MAX(ordinal) FROM backwave.job_transitions x WHERE x.job_id = jt.job_id
                  ) - :cap
                """,
                connection, transaction);
            AddIdList(prune, "j", slice);
            prune.Parameters.Add(Int("cap", options.Bounds.MaxTransitionsPerJob));
            await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // The set-valued transition row for the batch INSERT, serialized to JSON and unpacked by JSON_TABLE.
    // JobHex is the job id in the same byte order every other bind uses (Guid.ToByteArray), because JSON
    // has no RAW literal.
    private sealed record TransitionRow(string JobHex, int State, int Attempt, string? Detail);

    // The insert half of recording ONE transition. Returns the ordinal the row was assigned, so the
    // caller can decide whether the per-job-life cap is even in play, or NoTransitionRecorded when the
    // Job History Policy suppressed the write. The ordinal comes back on the insert's own round trip:
    // Oracle rejects RETURNING on an INSERT ... SELECT, so the new ordinal is a scalar sub-query in the
    // VALUES list and RETURNING reads back what it evaluated to. The batch recorder cannot use that trick
    // - RETURNING carries no multi-row result - and pays a read of its own instead.
    private async Task<long> AppendTransitionAsync(
        OracleConnection connection, OracleTransaction transaction, Guid jobId, JobState state,
        int attempt, DateTimeOffset now, CancellationToken cancellationToken, string? failureDetail)
    {
        // Job History Policy gates writes, not schema. Off appends no row at all; Transitions appends the
        // row but never the detail; the full rung keeps the clamped detail. The table always exists -
        // flipping the policy is config, never a migration.
        if (_historyPolicy == JobHistoryPolicy.Off)
        {
            return NoTransitionRecorded;
        }
        if (_historyPolicy == JobHistoryPolicy.Transitions)
        {
            failureDetail = null; // record the transition, but never the detail it would have carried
        }

        await using var insert = Cmd(
            """
            INSERT INTO backwave.job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail)
            VALUES (
                :id,
                (SELECT COALESCE(MAX(ordinal) + 1, 0) FROM backwave.job_transitions WHERE job_id = :id),
                :now, :state, :attempt, :detail)
            RETURNING ordinal INTO :ordinal
            """,
            connection, transaction);
        insert.Parameters.Add(Raw("id", jobId));
        insert.Parameters.Add(Tstz("now", now));
        insert.Parameters.Add(Int("state", (int)state));
        insert.Parameters.Add(Int("attempt", attempt));
        insert.Parameters.Add(Clob("detail", options.Bounds.ClampFailureDetail(failureDetail)));
        var assigned = OutLong("ordinal");
        insert.Parameters.Add(assigned);
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        return ((OracleDecimal)assigned.Value).ToInt64();
    }
    // ── §5.7 Schedules & minting ─────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask UpsertScheduleAsync(ScheduleRecord schedule, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Redefining a schedule keeps its Cursor: ticks already resolved never replay. The transaction
        // serializes concurrent first-upserts of the same new id - the MERGE's row probe plus PK are the
        // arbiter, so the loser converges rather than duplicating.
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            MERGE INTO backwave.schedules t
            USING (SELECT :id AS schedule_id FROM dual) s ON (NLSSORT(t.schedule_id, 'NLS_SORT=BINARY') = NLSSORT(s.schedule_id, 'NLS_SORT=BINARY'))
            WHEN MATCHED THEN UPDATE
                SET cron = :cron, wire_name = :wire, payload = :payload, queue = :queue,
                    time_zone_id = :zone, catch_up = :catchUp, no_overlap = :noOverlap
            WHEN NOT MATCHED THEN
                INSERT (schedule_id, cron, wire_name, payload, queue, cursor, time_zone_id, catch_up, no_overlap)
                VALUES (:id, :cron, :wire, :payload, :queue, :cursor, :zone, :catchUp, :noOverlap)
            """,
            connection, transaction);
        command.Parameters.Add(Str("id", schedule.ScheduleId));
        command.Parameters.Add(Str("cron", schedule.Cron));
        command.Parameters.Add(Str("wire", schedule.WireName));
        command.Parameters.Add(Blob("payload", schedule.Payload));
        command.Parameters.Add(Str("queue", schedule.Queue));
        command.Parameters.Add(StrN("zone", schedule.TimeZoneId));
        command.Parameters.Add(Int("catchUp", (int)schedule.CatchUp));
        command.Parameters.Add(Int("noOverlap", schedule.NoOverlap ? 1 : 0));
        command.Parameters.Add(Tstz("cursor", schedule.Cursor));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (OracleException exception) when (IsDuplicate(exception) && attempt < 5)
            {
                // A concurrent first-upsert of the same new id committed between this MERGE's not-matched
                // probe and its insert. The row now exists, so a retry converges on the matched-update
                // branch rather than duplicating.
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask RemoveScheduleAsync(string scheduleId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "DELETE FROM backwave.schedules WHERE NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')", connection, transaction);
        command.Parameters.Add(Str("id", scheduleId));
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<ScheduleSnapshot>> ListSchedulesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Payload is deliberately omitted from this hot-path listing: the mint planner never reads it, and
        // MintDue re-reads it from the row, so the per-poll load carries no blobs. A correlated NVL(...,0)
        // stands in for the illegal-in-a-select-list CASE WHEN EXISTS: ROWNUM = 1 short-circuits at the
        // first live member.
        await using var command = Cmd(
            """
            SELECT s.schedule_id, s.cron, s.wire_name, s.queue, s.cursor,
                   s.time_zone_id, s.catch_up, s.no_overlap, s.skipped_ticks,
                   NVL((SELECT 1 FROM backwave.jobs j
                        WHERE NLSSORT(j.schedule_id, 'NLS_SORT=BINARY') = NLSSORT(s.schedule_id, 'NLS_SORT=BINARY') AND j.state IN (0, 1, 2) AND ROWNUM = 1), 0) AS has_live
            FROM backwave.schedules s
            ORDER BY NLSSORT(s.schedule_id, 'NLS_SORT=BINARY')
            """,
            connection);

        var snapshots = new List<ScheduleSnapshot>();
        await using var reader = await ExecuteLobReaderAsync(command, UncappedTextPrefetchBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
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
                    Cursor = ReadTstz(reader, 4),
                    TimeZoneId = reader.IsDBNull(5) ? null : reader.GetString(5),
                    CatchUp = (CatchUpPolicy)reader.GetInt32(6),
                    NoOverlap = reader.GetInt32(7) != 0,
                    SkippedTicks = ParseSkippedTicks(ReadText(reader, 8)),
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
            await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

            // Cursor fencing: advancing the cursor claims the decision's ticks whole. Oracle has no OUTPUT,
            // so the fence UPDATE reports a rowcount and, when it won (1), a follow-up SELECT re-reads the
            // row this transaction now owns.
            int fenced;
            await using (var fence = Cmd(
                "UPDATE backwave.schedules SET cursor = :newCursor WHERE NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND cursor = :expected",
                connection, transaction))
            {
                fence.Parameters.Add(Str("id", decision.ScheduleId));
                fence.Parameters.Add(Tstz("newCursor", decision.NewCursor));
                fence.Parameters.Add(Tstz("expected", decision.ExpectedCursor));
                fenced = await fence.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            if (fenced == 0)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue; // another node already minted these ticks
            }

            (string WireName, byte[] Payload, string Queue, string SkippedTicks) schedule;
            await using (var select = Cmd(
                "SELECT wire_name, payload, queue, skipped_ticks FROM backwave.schedules WHERE NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')",
                connection, transaction))
            {
                select.Parameters.Add(Str("id", decision.ScheduleId));
                await using var reader = await ExecuteLobReaderAsync(select, options.Bounds.MaxPayloadBytes, SingleRow, cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw Invariant.Halt(
                        InvariantTrigger.GuaranteedRowAbsent,
                        $"Schedule '{decision.ScheduleId}' has no row, yet this transaction just won its cursor fence on that row.");
                }
                schedule = (reader.GetString(0), ReadBytes(reader, 1), reader.GetString(2), ReadText(reader, 3));
            }

            if (decision.SkippedTicks.Count > 0)
            {
                var combined = ParseSkippedTicks(schedule.SkippedTicks)
                    .Concat(decision.SkippedTicks)
                    .TakeLast(options.Bounds.MaxRecordedSkippedTicks)
                    .ToList();
                await using var record = Cmd(
                    "UPDATE backwave.schedules SET skipped_ticks = :ticks WHERE NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')",
                    connection, transaction);
                record.Parameters.Add(Str("id", decision.ScheduleId));
                record.Parameters.Add(Clob("ticks", RenderSkippedTicks(combined)));
                await record.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }

            // Crash after the cursor advanced, before the instances are minted: rollback must restore the
            // cursor so the ticks are minted, never silently lost.
            await FailpointAsync("mint-due", cancellationToken).ConfigureAwait(false);

            var mintedForDecision = 0;
            foreach (var tick in decision.Ticks)
            {
                var mintedId = JobIds.ForMintedTick(decision.ScheduleId, tick);
                await using var insert = Cmd(
                    """
                    INSERT INTO backwave.jobs (job_id, wire_name, payload, queue, state, due_time, schedule_id)
                    SELECT :id, :wire, :payload, :queue, 0, :due, :scheduleId FROM dual
                    WHERE NOT EXISTS (SELECT 1 FROM backwave.jobs WHERE job_id = :id)
                    """,
                    connection, transaction);
                insert.Parameters.Add(Raw("id", mintedId));
                insert.Parameters.Add(Str("wire", schedule.WireName));
                insert.Parameters.Add(Blob("payload", schedule.Payload));
                insert.Parameters.Add(Str("queue", schedule.Queue));
                insert.Parameters.Add(Tstz("due", tick));
                insert.Parameters.Add(Str("scheduleId", decision.ScheduleId));
                if (await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) > 0)
                {
                    mintedForDecision++;
                    // MintDue carries no `now`; the tick (the instance's due instant) is the deterministic
                    // timestamp for its first Scheduled transition.
                    await RecordTransitionAsync(connection, transaction, mintedId,
                        JobState.Scheduled, attempt: 0, tick, cancellationToken).ConfigureAwait(false);
                }
            }
            if (mintedForDecision > 0)
            {
                // Minted ticks are due by construction - hint the cluster (§8) in this same transaction.
                await PublishHintAsync(connection, transaction, schedule.Queue, cancellationToken).ConfigureAwait(false);
            }
            minted += mintedForDecision;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return minted;
    }

    // ── §5.10 Queue configuration ────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask SetConcurrencyLimitAsync(
        string queue, int? limit, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        // Serialize against an in-flight claim's first-config read: take the same row lock the claim read
        // path takes, so this first-ever limit serializes with a claim even before any queue_limits row
        // exists. Released at commit.
        await AcquireQueueConfigLockAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        await using (var command = Cmd(
            """
            MERGE INTO backwave.queue_limits t
            USING (SELECT :queue AS queue FROM dual) s ON (NLSSORT(t.queue, 'NLS_SORT=BINARY') = NLSSORT(s.queue, 'NLS_SORT=BINARY'))
            WHEN MATCHED THEN UPDATE SET max_concurrent = :limit
            WHEN NOT MATCHED THEN INSERT (queue, max_concurrent) VALUES (:queue, :limit)
            """,
            connection, transaction))
        {
            command.Parameters.Add(Str("queue", queue));
            command.Parameters.Add(IntN("limit", limit));
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await AppendAuditAsync(
            connection, transaction, actor, OperatorAction.SetConcurrencyLimit, queue, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        InvalidateQueueConfig(); // a limit set/cleared on this process is honored on the next claim
    }
    // ── §5.9 Monitor reads ───────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd($"SELECT {JobColumns} FROM backwave.jobs WHERE job_id = :id", connection);
        command.Parameters.Add(Raw("id", jobId));
        JobRecord? record;
        await using (var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxPayloadBytes, SingleRow, cancellationToken).ConfigureAwait(false))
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

        // Reads ONLY the output column, so a large blob never rides the listing/claim path. Null for an
        // unknown job or one that never set output; deleted with the job row under retention for free.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd("SELECT output FROM backwave.jobs WHERE job_id = :id", connection);
        command.Parameters.Add(Raw("id", jobId));
        await using var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxOutputBytes, SingleRow, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
        {
            return null;
        }
        return new ReadOnlyMemory<byte>(ReadBytes(reader, 0));
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobTransition>> GetJobHistoryAsync(
        Guid jobId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The Transition Log, oldest first. Rows are deleted with the job via FK cascade, so an absent or
        // purged job simply yields an empty timeline.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            SELECT ordinal, recorded_at, state, attempt, failure_detail
            FROM backwave.job_transitions WHERE job_id = :id ORDER BY ordinal
            """,
            connection);
        command.Parameters.Add(Raw("id", jobId));

        var transitions = new List<JobTransition>();
        await using var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxFailureDetailBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            transitions.Add(new JobTransition(
                reader.GetInt64(0),
                ReadTstz(reader, 1),
                ReadState(reader, 2),
                reader.GetInt32(3),
                ReadTextOrNull(reader, 4)));
        }
        return transitions;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<JobRecord>> ListJobsAsync(
        JobQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Only the filters a query actually uses become predicates: the catch-all (:x IS NULL OR col = :x)
        // form defeats index seeks.
        await using var command = new OracleCommand { Connection = connection, BindByName = true };
        var conditions = new List<string>();
        AppendScopeConditions(query, conditions, command);
        var newestFirst = query.SortDirection == JobSortDirection.NewestFirst;
        if (query.AfterSequence is { } after)
        {
            // The cursor is direction-relative: newest-first continues toward OLDER jobs.
            conditions.Add(newestFirst ? "sequence < :after" : "sequence > :after");
            command.Parameters.Add(Long("after", after));
        }
        var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
        var order = newestFirst ? "ORDER BY sequence DESC" : "ORDER BY sequence";
        command.CommandText = _schema.Rewrite(
            $"SELECT {JobColumns} FROM backwave.jobs {where} {order} FETCH FIRST :take ROWS ONLY");
        command.Parameters.Add(Int("take", Math.Min(query.MaxResults, options.Bounds.MaxMonitorPageSize)));

        var jobs = new List<JobRecord>();
        await using (var reader = await ExecuteLobReaderAsync(command, options.Bounds.MaxPayloadBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false))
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
            "SELECT MIN(queue), state, count(*) FROM backwave.jobs GROUP BY NLSSORT(queue, 'NLS_SORT=BINARY'), state "
            + "ORDER BY NLSSORT(queue, 'NLS_SORT=BINARY'), state",
            connection);

        var counts = new List<QueueStateCount>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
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
        await using var command = new OracleCommand { Connection = connection, BindByName = true };
        var conditions = new List<string>();
        AppendScopeConditions(query, conditions, command);
        var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
        command.CommandText = _schema.Rewrite($"SELECT count(*) FROM backwave.jobs {where}");
        return Convert.ToInt64(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false));
    }

    // Builds the §5.9 scope conditions shared by the job list, count, and facet reads - the scalar filters plus
    // the AND-ed tag predicates, each an EXISTS over job_tags correlated to the job row (has-key-any-value
    // omits the value condition). Everything is parameterized onto `command`. Pagination is NOT a scope
    // condition - the caller adds it. Empty key/value encode to the CHR(1) sentinel so a Label (empty key)
    // matches the stored form; key/value are plain (unquoted) column names.
    private static void AppendScopeConditions(JobQuery query, List<string> conditions, OracleCommand command)
    {
        if (query.State is { } state)
        {
            conditions.Add("state = :state");
            command.Parameters.Add(Int("state", (int)state));
        }
        if (query.Queue is { } queue)
        {
            conditions.Add("NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY')");
            command.Parameters.Add(Str("queue", queue));
        }
        if (query.WireName is { } wire)
        {
            conditions.Add("NLSSORT(wire_name, 'NLS_SORT=BINARY') = NLSSORT(:wire, 'NLS_SORT=BINARY')");
            command.Parameters.Add(Str("wire", wire));
        }
        if (query.ScheduleId is { } scheduleId)
        {
            conditions.Add("NLSSORT(schedule_id, 'NLS_SORT=BINARY') = NLSSORT(:scheduleId, 'NLS_SORT=BINARY')");
            command.Parameters.Add(Str("scheduleId", scheduleId));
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
                    + $"AND NLSSORT(t.key, 'NLS_SORT=BINARY') = NLSSORT(:{keyParam}, 'NLS_SORT=BINARY') AND NLSSORT(t.value, 'NLS_SORT=BINARY') = NLSSORT(:{valueParam}, 'NLS_SORT=BINARY'))");
                command.Parameters.Add(Str(keyParam, EncodeTag(predicate.Key)));
                command.Parameters.Add(Str(valueParam, EncodeTag(value)));
            }
            else
            {
                conditions.Add(
                    $"EXISTS (SELECT 1 FROM backwave.job_tags t WHERE t.job_id = jobs.job_id AND NLSSORT(t.key, 'NLS_SORT=BINARY') = NLSSORT(:{keyParam}, 'NLS_SORT=BINARY'))");
                command.Parameters.Add(Str(keyParam, EncodeTag(predicate.Key)));
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<TagFacet>> FacetAsync(
        string key, JobQuery? baseQuery = null, int maxResults = int.MaxValue, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new OracleCommand { Connection = connection, BindByName = true };
        command.Parameters.Add(Str("key", EncodeTag(key)));
        command.Parameters.Add(Int("max", Math.Max(0, maxResults)));

        // COUNT(*) counts distinct jobs: the primary key (job_id, key, value) holds a job's Tag once, and a group
        // holds the rows of one binary value. COUNT(DISTINCT job_id) over a group on NLSSORT returned one group for
        // prod and Prod on Oracle 23ai, under every NLS setting.
        var scope = string.Empty;
        if (baseQuery is not null)
        {
            var conditions = new List<string>();
            AppendScopeConditions(baseQuery, conditions, command);
            var where = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
            scope = $"AND job_id IN (SELECT job_id FROM backwave.jobs {where})";
        }
        command.CommandText = _schema.Rewrite(
            $"SELECT MIN(value), COUNT(*) FROM backwave.job_tags WHERE NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:key, 'NLS_SORT=BINARY') {scope} "
            + "GROUP BY NLSSORT(value, 'NLS_SORT=BINARY') "
            + "ORDER BY COUNT(*) DESC, NLSSORT(value, 'NLS_SORT=BINARY') "
            + "FETCH FIRST :max ROWS ONLY");

        var facets = new List<TagFacet>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            facets.Add(new TagFacet(DecodeTag(reader.GetString(0)), reader.GetInt32(1)));
        }
        return facets;
    }

    // The LIKE seeks the folded index, but LIKE follows NLS_COMP and has no NLSSORT form. The binary check drops
    // the rows a linguistic LIKE matches beyond the prefix. An empty prefix, which Oracle binds as NULL, matches
    // every row.
    private static string FoldedPrefixMatch(string foldedColumn)
        => $"{foldedColumn} LIKE LOWER(:prefix) || '%' ESCAPE '\\' AND (:rawPrefix IS NULL OR "
            + $"NLSSORT(SUBSTR({foldedColumn}, 1, LENGTH(LOWER(:rawPrefix))), 'NLS_SORT=BINARY') = NLSSORT(LOWER(:rawPrefix), 'NLS_SORT=BINARY'))";

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<TagSuggestion>> SuggestTagsAsync(
        TagSuggestQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var limit = Math.Clamp(query.MaxResults, 1, TagSuggestQuery.MaxSuggestResults);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new OracleCommand { Connection = connection, BindByName = true };
        command.Parameters.Add(Int("limit", limit));
        // Oracle has no row-value comparison, so each keyset > is expanded to the lead-strict-or-equal-
        // then-next form. LOWER('') is NULL and NULL || '%' is '%', so an empty prefix matches all.
        command.Parameters.Add(Str("prefix", EscapeLike(query.Prefix)));
        command.Parameters.Add(Str("rawPrefix", query.Prefix));

        var suggestions = new List<TagSuggestion>();
        if (query.Key is not null)
        {
            // Under NLS_COMP = LINGUISTIC a DISTINCT or a GROUP BY of the column merges values
            // that NLS_SORT ranks equal, so each subquery groups on the binary key and reads MIN of the group,
            // whose values are all the same bytes.
            command.Parameters.Add(Str("key", EncodeTag(query.Key)));
            var cursor = string.Empty;
            if (query.After is { } after)
            {
                command.Parameters.Add(Str("av", after.Value));
                cursor = "AND (NLSSORT(value_lower, 'NLS_SORT=BINARY') > NLSSORT(LOWER(:av), 'NLS_SORT=BINARY') "
                    + "OR (NLSSORT(value_lower, 'NLS_SORT=BINARY') = NLSSORT(LOWER(:av), 'NLS_SORT=BINARY') AND NLSSORT(value, 'NLS_SORT=BINARY') > NLSSORT(:av, 'NLS_SORT=BINARY'))) ";
            }
            command.CommandText = _schema.Rewrite(
                "SELECT value FROM ("
                + "SELECT MIN(value) AS value, MIN(value_lower) AS value_lower FROM backwave.job_tags "
                + $"WHERE NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:key, 'NLS_SORT=BINARY') AND {FoldedPrefixMatch("value_lower")} "
                + cursor
                + "GROUP BY NLSSORT(value, 'NLS_SORT=BINARY'), NLSSORT(value_lower, 'NLS_SORT=BINARY')"
                + ") ORDER BY NLSSORT(value_lower, 'NLS_SORT=BINARY'), NLSSORT(value, 'NLS_SORT=BINARY') "
                + "FETCH FIRST :limit ROWS ONLY");

            await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                suggestions.Add(new TagSuggestion(query.Key, DecodeTag(reader.GetString(0))));
            }
            return suggestions;
        }

        var stageOneCursor = string.Empty;
        if (query.After is { } cursorItem)
        {
            var section = cursorItem.IsLabel ? 0 : 1;
            var name = cursorItem.IsLabel ? cursorItem.Value : cursorItem.Key;
            command.Parameters.Add(Int("sec", section));
            command.Parameters.Add(Str("an", name));
            stageOneCursor = "WHERE (section > :sec OR (section = :sec AND ("
                + "NLSSORT(LOWER(name), 'NLS_SORT=BINARY') > NLSSORT(LOWER(:an), 'NLS_SORT=BINARY') "
                + "OR (NLSSORT(LOWER(name), 'NLS_SORT=BINARY') = NLSSORT(LOWER(:an), 'NLS_SORT=BINARY') "
                + "AND NLSSORT(name, 'NLS_SORT=BINARY') > NLSSORT(:an, 'NLS_SORT=BINARY'))))) ";
        }
        command.Parameters.Add(Str("emptyKey", EncodeTag(string.Empty)));
        command.CommandText = _schema.Rewrite(
            "WITH tokens AS ("
            + "SELECT 0 AS section, name FROM (SELECT MIN(value) AS name FROM backwave.job_tags "
            + $"WHERE NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:emptyKey, 'NLS_SORT=BINARY') AND {FoldedPrefixMatch("value_lower")} "
            + "GROUP BY NLSSORT(value, 'NLS_SORT=BINARY')) "
            + "UNION ALL "
            + "SELECT 1 AS section, name FROM (SELECT MIN(key) AS name FROM backwave.job_tags "
            + $"WHERE NLSSORT(key, 'NLS_SORT=BINARY') <> NLSSORT(:emptyKey, 'NLS_SORT=BINARY') AND {FoldedPrefixMatch("key_lower")} "
            + "GROUP BY NLSSORT(key, 'NLS_SORT=BINARY'))) "
            + "SELECT section, name FROM tokens "
            + stageOneCursor
            + "ORDER BY section, NLSSORT(LOWER(name), 'NLS_SORT=BINARY'), NLSSORT(name, 'NLS_SORT=BINARY') "
            + "FETCH FIRST :limit ROWS ONLY");

        await using var stageOneReader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await stageOneReader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = DecodeTag(stageOneReader.GetString(1));
            suggestions.Add(stageOneReader.GetInt32(0) == 0
                ? new TagSuggestion(string.Empty, name)
                : new TagSuggestion(name, string.Empty));
        }
        return suggestions;
    }

    // Escape the LIKE metacharacters (backslash first, then % and _) so a typed prefix is matched
    // literally; the caller appends the '%' wildcard and uses ESCAPE '\'. Oracle LIKE has no character-
    // class opener, so '[' needs no escape (unlike T-SQL).
    private static string EscapeLike(string prefix)
        => prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<QueueSettings>> ListQueueSettingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // The Pause flag and Concurrency Limit share the one queue_limits row the claim path already
        // reads, so the operational settings read is a single scan of it.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT queue, paused, max_concurrent FROM backwave.queue_limits ORDER BY NLSSORT(queue, 'NLS_SORT=BINARY')", connection);

        var settings = new List<QueueSettings>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            settings.Add(new QueueSettings(
                reader.GetString(0), reader.GetInt32(1) != 0, reader.IsDBNull(2) ? null : reader.GetInt32(2)));
        }
        return settings;
    }
    // ── Workflows ─────────────────────────────────────────────────────────────────
    //
    // The full Networked-Adapter surface, byte-for-byte equivalent to the In-Memory reference. The whole
    // graph commits in ONE transaction - all-or-nothing - and under Transactional Enqueue it rides the
    // CALLER's transaction, so the co-resident whole-Workflow guarantee falls out.

    /// <inheritdoc/>
    public async ValueTask<WorkflowEnqueueResult> EnqueueWorkflowAsync(
        WorkflowDefinition workflow, DateTimeOffset now, System.Data.Common.DbTransaction? transaction = null,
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
        OracleConnection connection, OracleTransaction transaction, WorkflowDefinition workflow,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Admission rules for the whole graph, validated BEFORE any insert - a single bad member rejects
        // the whole batch and (because every write is in this transaction) leaves the store untouched.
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
        // Allowed parents: new members plus (on append) the existing members of this Workflow that the batch names.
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

        // The existence check above is an unlocked read, so two concurrent creates of the same id can both
        // pass it and then race the writes below. The primary keys are the arbiter - the ORA-00001 catch
        // on each insert maps the loser to a defined result, never a raw PK violation. This failpoint parks
        // a create PAST every check so a test can pin that race; a no-op in production.
        await FailpointAsync("workflow-apply", cancellationToken).ConfigureAwait(false);

        // Apply. Append leaves the existing Workflows row untouched; only a creation writes the row.
        if (!workflow.IsAppend)
        {
            await using var insertRow = Cmd(
                """
                INSERT INTO backwave.workflows (workflow_id, name, created_at, retention, restarted_from)
                VALUES (:id, :name, :createdAt, :retention, :restartedFrom)
                """,
                connection, transaction);
            insertRow.Parameters.Add(Raw("id", workflow.WorkflowId));
            insertRow.Parameters.Add(Clob("name", workflow.Name));
            insertRow.Parameters.Add(Tstz("createdAt", now));
            insertRow.Parameters.Add(Int("retention", (int)workflow.Retention));
            insertRow.Parameters.Add(RawN("restartedFrom", workflow.RestartedFrom));
            try
            {
                await insertRow.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OracleException exception) when (IsDuplicate(exception))
            {
                // A concurrent create won this id first. Nothing else is written yet, so the whole graph
                // rolls back and the caller gets the defined duplicate result.
                return WorkflowEnqueueResult.DuplicateWorkflow;
            }
        }

        // Members in dependency order (parents before children), each stamped with the WorkflowId.
        // EnqueueCoreAsync re-runs the §5.1 insert path so already-terminal in-workflow parents resolve
        // the latch identically (the ordering makes that a no-op here - parents are still live when their
        // children insert).
        foreach (var member in TopologicallyOrdered(workflow.Members))
        {
            var applied = await EnqueueCoreAsync(connection, transaction, member, now, cancellationToken, workflow.WorkflowId)
                .ConfigureAwait(false);
            // A concurrent create can insert a member with the same JobId after this batch's existence
            // check passed; the member insert's NOT EXISTS guard / ORA-00001 catch reports it as Duplicate.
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

        // Structural edges: immutable, recorded once, so the graph view stays total even after the live
        // gating edges (job_parents) resolve away. Append adds its new edges to the set.
        foreach (var member in workflow.Members)
        {
            foreach (var parent in member.Parents)
            {
                await using var edge = Cmd(
                    """
                    INSERT INTO backwave.workflow_edges (workflow_id, parent_id, child_id)
                    SELECT :workflowId, :parent, :child FROM dual
                    WHERE NOT EXISTS (
                        SELECT 1 FROM backwave.workflow_edges
                        WHERE workflow_id = :workflowId AND parent_id = :parent AND child_id = :child)
                    """,
                    connection, transaction);
                edge.Parameters.Add(Raw("workflowId", workflow.WorkflowId));
                edge.Parameters.Add(Raw("parent", parent));
                edge.Parameters.Add(Raw("child", member.JobId));
                try
                {
                    await edge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OracleException exception) when (IsDuplicate(exception))
                {
                    // Structural edges are immutable and recorded once, so a duplicate is a no-op - but the
                    // unlocked NOT EXISTS does not serialize two concurrent same-workflow appends of the
                    // same edge; the loser hits the primary key. Swallow it so the edge converges
                    // idempotently.
                }
            }
        }

        return WorkflowEnqueueResult.Ok;
    }

    // Oracle has no shared row lock, so appends to one workflow run one at a time. The lock orders the
    // append against a cancel mark until the append commits.
    private async ValueTask<WorkflowEnqueueResult> LockAppendTargetAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT cancelled_at FROM backwave.workflows WHERE workflow_id = :id FOR UPDATE", connection, transaction);
        command.Parameters.Add(Raw("id", workflowId));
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
            "UPDATE backwave.workflows SET cancelled_at = COALESCE(cancelled_at, :now) WHERE workflow_id = :id",
            connection);
        command.Parameters.Add(Raw("id", workflowId));
        command.Parameters.Add(Tstz("now", now));
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private async ValueTask<bool> WorkflowExistsAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT 1 FROM backwave.workflows WHERE workflow_id = :id", connection, transaction);
        command.Parameters.Add(Raw("id", workflowId));
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async ValueTask<bool> JobExistsAsync(
        OracleConnection connection, OracleTransaction transaction, Guid jobId, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT 1 FROM backwave.jobs WHERE job_id = :id", connection, transaction);
        command.Parameters.Add(Raw("id", jobId));
        return await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>The ids among <paramref name="jobIds"/> that are already members of the workflow.</summary>
    private async ValueTask<HashSet<Guid>> ExistingMembersAsync(
        OracleConnection connection, OracleTransaction transaction, Guid workflowId, IReadOnlyList<Guid> jobIds,
        CancellationToken cancellationToken)
    {
        var members = new HashSet<Guid>();
        foreach (var slice in jobIds.Chunk(MaxInListIds))
        {
            await using var command = Cmd(
                $"SELECT job_id FROM backwave.jobs WHERE job_id IN ({ParameterList("p", slice.Length)}) AND workflow_id = :id",
                connection, transaction);
            AddIdList(command, "p", slice);
            command.Parameters.Add(Raw("id", workflowId));
            await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(ReadGuid(reader, 0));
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

        // Each Workflow's status is a projection of its members' states. One pass over the member states
        // grouped by workflow_id, joined to the Workflows rows. Ordered by created_at (oldest first),
        // workflow_id as the stable tiebreak.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var statesByWorkflow = new Dictionary<Guid, List<JobState>>();
        await using (var members = Cmd(
            "SELECT workflow_id, state FROM backwave.jobs WHERE workflow_id IS NOT NULL", connection))
        {
            await using var reader = (OracleDataReader)await members.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var wf = ReadGuid(reader, 0);
                (statesByWorkflow.TryGetValue(wf, out var list) ? list : statesByWorkflow[wf] = [])
                    .Add(ReadState(reader, 1));
            }
        }

        var snapshots = new List<WorkflowSnapshot>();
        await using (var workflows = Cmd(
            "SELECT workflow_id, name, created_at, restarted_from FROM backwave.workflows " +
            "ORDER BY created_at, workflow_id", connection))
        {
            await using var reader = await ExecuteLobReaderAsync(workflows, UncappedTextPrefetchBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var workflowId = ReadGuid(reader, 0);
                var states = statesByWorkflow.GetValueOrDefault(workflowId) ?? [];
                snapshots.Add(new WorkflowSnapshot
                {
                    WorkflowId = workflowId,
                    Name = ReadTextOrNull(reader, 1),
                    CreatedAt = ReadTstz(reader, 2),
                    Status = WorkflowStatusProjection.Project(states),
                    MemberCount = states.Count,
                    RestartedFrom = reader.IsDBNull(3) ? null : ReadGuid(reader, 3),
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
        // states are read, in IN-list slices, so the work is bounded by the page, not the store.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var newestFirst = query.SortDirection == WorkflowSortDirection.NewestFirst;
        var page = new List<(Guid WorkflowId, string? Name, DateTimeOffset CreatedAt, Guid? RestartedFrom)>();
        await using (var workflows = new OracleCommand { Connection = connection, BindByName = true })
        {
            var where = string.Empty;
            if (query.After is { } after)
            {
                where = newestFirst
                    ? "WHERE created_at < :at OR (created_at = :at AND workflow_id < :id) "
                    : "WHERE created_at > :at OR (created_at = :at AND workflow_id > :id) ";
                workflows.Parameters.Add(Tstz("at", after.CreatedAt));
                workflows.Parameters.Add(Raw("id", after.WorkflowId));
            }
            var order = newestFirst ? "ORDER BY created_at DESC, workflow_id DESC" : "ORDER BY created_at, workflow_id";
            workflows.CommandText = _schema.Rewrite(
                $"SELECT workflow_id, name, created_at, restarted_from FROM backwave.workflows {where}{order} FETCH FIRST :take ROWS ONLY");
            workflows.Parameters.Add(Int("take", query.ClampedMaxResults(options.Bounds)));
            await using var reader = await ExecuteLobReaderAsync(workflows, UncappedTextPrefetchBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                page.Add((
                    ReadGuid(reader, 0),
                    ReadTextOrNull(reader, 1),
                    ReadTstz(reader, 2),
                    reader.IsDBNull(3) ? null : ReadGuid(reader, 3)));
            }
        }

        var statesByWorkflow = new Dictionary<Guid, List<JobState>>();
        foreach (var slice in page.Select(w => w.WorkflowId).Chunk(MaxInListIds))
        {
            await using var members = Cmd(
                $"SELECT workflow_id, state FROM backwave.jobs WHERE workflow_id IN ({ParameterList("w", slice.Length)})", connection);
            AddIdList(members, "w", slice);
            await using var reader = (OracleDataReader)await members.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var wf = ReadGuid(reader, 0);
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
            "SELECT name, created_at, restarted_from FROM backwave.workflows WHERE workflow_id = :id", connection))
        {
            row.Parameters.Add(Raw("id", workflowId));
            await using var reader = await ExecuteLobReaderAsync(row, UncappedTextPrefetchBytes, SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            name = ReadTextOrNull(reader, 0);
            createdAt = ReadTstz(reader, 1);
            restartedFrom = reader.IsDBNull(2) ? null : ReadGuid(reader, 2);
        }

        // Members in enqueue order (sequence); the graph stays total because the structural edges are never
        // deleted (unlike job_parents). Hydrate Tags so a member's full JobRecord matches reads.
        var members = new List<JobRecord>();
        await using (var memberRows = Cmd(
            $"SELECT {JobColumns} FROM backwave.jobs WHERE workflow_id = :id ORDER BY sequence", connection))
        {
            memberRows.Parameters.Add(Raw("id", workflowId));
            await using var reader = await ExecuteLobReaderAsync(memberRows, options.Bounds.MaxPayloadBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(ReadJob(reader));
            }
        }
        var hydrated = await WithTagsAsync(connection, members, cancellationToken).ConfigureAwait(false);

        var edges = new List<WorkflowEdge>();
        await using (var edgeRows = Cmd(
            "SELECT parent_id, child_id FROM backwave.workflow_edges WHERE workflow_id = :id " +
            "ORDER BY parent_id, child_id", connection))
        {
            edgeRows.Parameters.Add(Raw("id", workflowId));
            await using var reader = (OracleDataReader)await edgeRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                edges.Add(new WorkflowEdge(ReadGuid(reader, 0), ReadGuid(reader, 1)));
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
        // parent_id rows are exactly its still-gating parents - never the full original set.
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var gatingParents = new List<Guid>();
        await using (var parents = Cmd(
            "SELECT parent_id FROM backwave.job_parents WHERE child_id = :id ORDER BY parent_id", connection))
        {
            parents.Parameters.Add(Raw("id", jobId));
            await using var reader = (OracleDataReader)await parents.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                gatingParents.Add(ReadGuid(reader, 0));
            }
        }

        var children = new List<Guid>();
        await using (var childRows = Cmd(
            "SELECT child_id FROM backwave.job_parents WHERE parent_id = :id ORDER BY child_id", connection))
        {
            childRows.Parameters.Add(Raw("id", jobId));
            await using var reader = (OracleDataReader)await childRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                children.Add(ReadGuid(reader, 0));
            }
        }
        return new DependencyEdges(gatingParents, children);
    }
    // ── §5.11 Retention sweep ────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<int> PurgeTerminalAsync(
        TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        // Workflow-aware retention, byte-equivalent to InMemoryJobStore: a NON-workflow job keeps the
        // per-job rule (terminal_at <= :before); a Workflow member is eligible only once the WHOLE Workflow
        // has drained (no member still non-terminal) AND the DRAIN instant - max member terminal_at - is
        // <= :before, so the window starts at the drain point and the graph stays coherent for the
        // Workflow's whole life. Oracle has no WITH before DELETE, so the CTEs live inside the IN subquery,
        // and the ORDER BY-then-ROWNUM inline view caps the batch after the ordering is applied. Oracle has no
        // multi-row RETURNING in SQL, so a block collects the deleted rows' workflow ids, and the ids of those
        // outside a workflow, into SQL collections and returns them as cursors. The batch is the prune's, so the
        // prune checks every workflow the purge touched.
        //
        // Oracle has no row-value comparison, so each key bound is written as a range on terminal_at with a
        // tie-break on sequence, which keeps the range scan on (state, terminal_at, sequence).
        // The DELETE checks the state and terminal_at of a job outside a workflow on the row itself, so a job that
        // left the class after the statement's snapshot restarts the statement instead of going.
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
            SELECT terminal_at, sequence FROM (
                SELECT k.terminal_at, k.sequence, ROWNUM AS n FROM (
                    SELECT terminal_at, sequence FROM (
                        SELECT terminal_at, sequence FROM backwave.jobs
                        WHERE state = :stateA AND terminal_at <= :before
                          AND terminal_at >= :fromAt AND (terminal_at > :fromAt OR sequence > :fromSequence)
                        ORDER BY terminal_at, sequence)
                    WHERE ROWNUM <= :window
                    UNION ALL
                    SELECT terminal_at, sequence FROM (
                        SELECT terminal_at, sequence FROM backwave.jobs
                        WHERE state = :stateB AND terminal_at <= :before
                          AND terminal_at >= :fromAt AND (terminal_at > :fromAt OR sequence > :fromSequence)
                        ORDER BY terminal_at, sequence)
                    WHERE ROWNUM <= :window
                    ORDER BY terminal_at, sequence
                ) k
                WHERE ROWNUM <= :window
            ) WHERE n = :window
            """,
            connection))
        {
            readMovingEnd.Parameters.Add(Int("stateA", (int)stateA));
            readMovingEnd.Parameters.Add(Int("stateB", (int)stateB));
            readMovingEnd.Parameters.Add(Tstz("before", terminalBefore));
            readMovingEnd.Parameters.Add(Tstz("fromAt", from.TerminalAt));
            readMovingEnd.Parameters.Add(Long("fromSequence", from.Sequence));
            readMovingEnd.Parameters.Add(Int("window", window));
            await using var reader = (OracleDataReader)await readMovingEnd.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                movingEnd = new PurgeWindow(ReadTstz(reader, 0), reader.GetInt64(1));
            }
        }
        var to = movingEnd ?? new PurgeWindow(terminalBefore, long.MaxValue);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            """
            DECLARE
                deleted sys.odcirawlist;
                deleted_jobs sys.odcirawlist;
                standalone sys.odcirawlist := sys.odcirawlist();
            BEGIN
            DELETE FROM backwave.jobs
            WHERE job_id IN (
                WITH newest AS (
                    SELECT job_id, workflow_id FROM (
                        SELECT job_id, workflow_id FROM backwave.jobs
                        WHERE state = :stateA AND terminal_at <= :before
                        ORDER BY terminal_at DESC, sequence DESC)
                    WHERE ROWNUM <= :window
                    UNION ALL
                    SELECT job_id, workflow_id FROM (
                        SELECT job_id, workflow_id FROM backwave.jobs
                        WHERE state = :stateB AND terminal_at <= :before
                        ORDER BY terminal_at DESC, sequence DESC)
                    WHERE ROWNUM <= :window
                ), moving AS (
                    SELECT job_id, workflow_id FROM (
                        SELECT job_id, workflow_id FROM backwave.jobs
                        WHERE state = :stateA
                          AND terminal_at >= :fromAt AND (terminal_at > :fromAt OR sequence > :fromSequence)
                          AND terminal_at <= :toAt AND (terminal_at < :toAt OR sequence <= :toSequence)
                        ORDER BY terminal_at, sequence)
                    WHERE ROWNUM <= :window
                    UNION ALL
                    SELECT job_id, workflow_id FROM (
                        SELECT job_id, workflow_id FROM backwave.jobs
                        WHERE state = :stateB
                          AND terminal_at >= :fromAt AND (terminal_at > :fromAt OR sequence > :fromSequence)
                          AND terminal_at <= :toAt AND (terminal_at < :toAt OR sequence <= :toSequence)
                        ORDER BY terminal_at, sequence)
                    WHERE ROWNUM <= :window
                ), region AS (
                    SELECT job_id, workflow_id FROM newest
                    UNION
                    SELECT job_id, workflow_id FROM moving
                ), drained AS (
                    SELECT m.workflow_id FROM backwave.jobs m
                    WHERE m.workflow_id IN (SELECT workflow_id FROM region)
                    GROUP BY m.workflow_id
                    HAVING MIN(CASE WHEN m.state IN (3, 4, 5, 6) THEN 1 ELSE 0 END) = 1 AND MAX(m.terminal_at) <= :before
                       AND MAX(CASE WHEN m.state IN (5, 6) THEN 1 ELSE 0 END) = :dead
                ), due AS (
                    SELECT job_id FROM region WHERE workflow_id IS NULL
                    UNION ALL
                    SELECT m.job_id FROM backwave.jobs m WHERE m.workflow_id IN (SELECT workflow_id FROM drained)
                )
                SELECT job_id FROM (
                    SELECT j.job_id
                    FROM backwave.jobs j
                    WHERE j.job_id IN (SELECT job_id FROM due)
                    ORDER BY j.terminal_at, j.sequence
                ) WHERE ROWNUM <= :max
            )
              AND (workflow_id IS NOT NULL OR (state IN (:stateA, :stateB) AND terminal_at <= :before))
            RETURNING workflow_id, job_id BULK COLLECT INTO deleted, deleted_jobs;
            FOR i IN 1 .. deleted.COUNT LOOP
                IF deleted(i) IS NULL THEN
                    standalone.EXTEND;
                    standalone(standalone.COUNT) := deleted_jobs(i);
                END IF;
            END LOOP;
            OPEN :purged FOR SELECT column_value FROM TABLE(deleted);
            OPEN :standalone FOR SELECT column_value FROM TABLE(standalone);
            END;
            """,
            connection, transaction);
        command.Parameters.Add(Int("stateA", (int)stateA));
        command.Parameters.Add(Int("stateB", (int)stateB));
        command.Parameters.Add(Tstz("before", terminalBefore));
        command.Parameters.Add(Int("dead", stateClass == TerminalStateClass.DeadLetteredOrQuarantined ? 1 : 0));
        command.Parameters.Add(Tstz("fromAt", from.TerminalAt));
        command.Parameters.Add(Long("fromSequence", from.Sequence));
        command.Parameters.Add(Tstz("toAt", to.TerminalAt));
        command.Parameters.Add(Long("toSequence", to.Sequence));
        command.Parameters.Add(Int("window", window));
        var max = Math.Min(maxJobs, PruneBatch);
        command.Parameters.Add(Int("max", max));
        var cursor = command.Parameters.Add(new OracleParameter("purged", OracleDbType.RefCursor, ParameterDirection.Output));
        var standaloneCursor = command.Parameters.Add(new OracleParameter("standalone", OracleDbType.RefCursor, ParameterDirection.Output));
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        var purged = 0;
        var touched = new HashSet<Guid>();
        using var refCursor = (OracleRefCursor)cursor.Value;
        await using (var reader = refCursor.GetDataReader())
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                purged++;
                if (!reader.IsDBNull(0))
                {
                    touched.Add(ReadGuid(reader, 0));
                }
            }
        }
        var purgedOutsideWorkflows = new List<Guid>();
        using var standaloneRefCursor = (OracleRefCursor)standaloneCursor.Value;
        await using (var reader = standaloneRefCursor.GetDataReader())
        {
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                purgedOutsideWorkflows.Add(ReadGuid(reader, 0));
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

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
            "SELECT state_class, terminal_at, sequence, latest_cutoff, stalls, wrapped_cutoff FROM backwave.purge_walks",
            connection);
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        var walks = new List<PurgeWalkStatus>();
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            walks.Add(ReadPurgeWalk(reader, 1).ToStatus((TerminalStateClass)reader.GetInt32(0)));
        }
        return walks;
    }

    internal async Task<PurgeWalk> ReadPurgeWalkAsync(
        OracleConnection connection, TerminalStateClass stateClass, CancellationToken cancellationToken)
    {
        await using var command = Cmd(
            "SELECT terminal_at, sequence, latest_cutoff, stalls, wrapped_cutoff FROM backwave.purge_walks WHERE state_class = :class",
            connection);
        command.Parameters.Add(Int("class", (int)stateClass));
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false) ? ReadPurgeWalk(reader, 0) : PurgeWalk.Initial;
    }

    private static PurgeWalk ReadPurgeWalk(OracleDataReader reader, int first) => new(
        new PurgeWindow(ReadTstz(reader, first), reader.GetInt64(first + 1)),
        ReadTstz(reader, first + 2),
        reader.GetInt32(first + 3),
        reader.IsDBNull(first + 4) ? null : ReadTstz(reader, first + 4));

    internal async Task TryMovePurgeWalkAsync(
        OracleConnection connection, TerminalStateClass stateClass, PurgeWalk read, PurgeWalk next,
        CancellationToken cancellationToken)
    {
        if (next == read)
        {
            return;
        }
        await using var command = Cmd(
            """
            MERGE INTO backwave.purge_walks w
            USING (SELECT :class AS state_class FROM dual) c ON (w.state_class = c.state_class)
            WHEN MATCHED THEN UPDATE
                SET w.terminal_at = :toAt, w.sequence = :toSequence, w.latest_cutoff = :toLatest, w.stalls = :toStalls,
                    w.wrapped_cutoff = :toWrapped
                WHERE w.terminal_at = :fromAt AND w.sequence = :fromSequence
                  AND w.latest_cutoff = :fromLatest AND w.stalls = :fromStalls
                  AND (w.wrapped_cutoff = :fromWrapped OR (w.wrapped_cutoff IS NULL AND :fromWrapped IS NULL))
            WHEN NOT MATCHED THEN INSERT (state_class, terminal_at, sequence, latest_cutoff, stalls, wrapped_cutoff)
                VALUES (:class, :toAt, :toSequence, :toLatest, :toStalls, :toWrapped)
            """,
            connection);
        command.Parameters.Add(Int("class", (int)stateClass));
        command.Parameters.Add(Tstz("fromAt", read.From.TerminalAt));
        command.Parameters.Add(Long("fromSequence", read.From.Sequence));
        command.Parameters.Add(Tstz("fromLatest", read.LatestCutoff));
        command.Parameters.Add(Int("fromStalls", read.Stalls));
        command.Parameters.Add(Tstz("toAt", next.From.TerminalAt));
        command.Parameters.Add(Long("toSequence", next.From.Sequence));
        command.Parameters.Add(Tstz("toLatest", next.LatestCutoff));
        command.Parameters.Add(Int("toStalls", next.Stalls));
        command.Parameters.Add(TstzN("fromWrapped", read.WrappedCutoff));
        command.Parameters.Add(TstzN("toWrapped", next.WrappedCutoff));
        try
        {
            await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OracleException exception) when (IsDuplicate(exception))
        {
        }
    }

    // When a Workflow's last member is purged, drop its now-orphaned identity row (structural edges
    // cascade via FK) so the tables never leak rows for Workflows with no surviving jobs. It runs after
    // the job delete commits: an append holds its workflow row while it locks parent job rows, so one
    // transaction that held deleted job rows while it waited on a workflow row could deadlock with it.
    // An append holds FOR UPDATE on its workflow row until it commits, so SKIP LOCKED passes over a row
    // an append is filling, and a later append waits for this one and then finds no row. The job check
    // runs as its own statement after the lock, so its snapshot sees every append that committed before
    // it. In one DELETE, the check reads as of the statement start and deletes a row an append just
    // committed a job into.
    //
    // A call reads a bounded set of rows whatever the size of the store. It checks the workflows its purge touched,
    // and a window of the next workflows rows in key order. The window finds a row that an earlier call left empty: a
    // crash between the purge and this transaction, a row the lock skipped, or a run whose inbox row another
    // transaction held. The window takes what the touched workflows leave of the batch, but never less than a tenth of
    // it, so it moves on while every purge is full, and it starts over at the first key once it reads the last row.
    // So a call deletes at most a batch of empty rows and a tenth more. A second window of the same size finds the
    // inbox rows of runs that have no workflow at all.
    //
    // An agent run's inbox row comes first, as in every inbox op. The sweep takes the inbox rows of the runs that
    // have an empty workflow or no workflow at all, SKIP LOCKED, and then only a workflows row whose run's inbox
    // row it took or whose run has none. A post holds its run's inbox row and never the workflows row, so this is
    // what keeps the sweep from deleting a segment under an open post and waiting on the post's signal insert,
    // which deadlocks once the post's transaction appends to the segment. The check under the lock repeats the
    // inbox test: a run's first take commits its row before it locks it, so a row the lock statement missed is
    // there by the check, or the post reads the segment after the check and finds no member. A run's taken dedupe
    // keys go with the last workflow that holds its $run row or one of its signals, and the inbox rows the sweep
    // took whose run has no workflow left go last.
    //
    // A node on an older schema version deletes an empty segment and leaves its run budgets and reservations. So the
    // sweep also purges them for each segment whose workflows row is gone and that still holds a run budget or a
    // closed reservation, and charges a Reserved one of it at its bound as the reclaim would. A segment with only
    // Reserved ones waits for the reclaim. A job outside any workflow reserves under its own id, which has no
    // workflows row, so its budgets and reservations stay while the job does.
    private async Task PruneEmptyWorkflowsAsync(
        OracleConnection connection, IReadOnlyCollection<Guid> touched, IReadOnlyCollection<Guid> purgedOutsideWorkflows,
        CancellationToken cancellationToken)
    {
        var batch = PruneBatch;
        var from = _pruneFrom;
        List<Guid> touchedList = [.. touched];
        var windowSize = PruneWindow.Size(batch, touchedList.Count);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        var workflowKeys = await ReadKeysFromAsync(
            "SELECT workflow_id FROM (SELECT w.workflow_id FROM backwave.workflows w WHERE w.workflow_id >= :keyFrom ORDER BY w.workflow_id) WHERE ROWNUM <= :keyCount",
            from.Workflows, windowSize + 1, connection, transaction, cancellationToken).ConfigureAwait(false);
        var inboxKeys = await ReadKeysFromAsync(
            "SELECT run_id FROM (SELECT i.run_id FROM backwave.agent_inboxes i WHERE i.run_id >= :keyFrom ORDER BY i.run_id) WHERE ROWNUM <= :keyCount",
            from.Inboxes, windowSize + 1, connection, transaction, cancellationToken).ConfigureAwait(false);
        var budgetKeys = await ReadKeysFromAsync(
            BudgetOwnersWindowSql, from.Budgets, windowSize + 1, connection, transaction, cancellationToken).ConfigureAwait(false);
        var reservationKeys = await ReadKeysFromAsync(
            ReservationOwnersWindowSql, from.Reservations, windowSize + 1, connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        var (workflows, nextWorkflow) = PruneWindow.Take(workflowKeys, windowSize);
        var (orphanInboxes, nextInbox) = PruneWindow.Take(inboxKeys, windowSize);
        var (budgetOwners, nextBudget) = PruneWindow.Take(budgetKeys, windowSize);
        var (reservationOwners, nextReservation) = PruneWindow.Take(reservationKeys, windowSize);
        var next = new PruneWindow(nextWorkflow, nextInbox, nextBudget, nextReservation);
        List<Guid> candidates = [.. touchedList.Union(workflows)];
        var candidateIds = candidates.Count == 0 ? "NULL" : ParameterList("c", candidates.Count);
        var orphanIds = orphanInboxes.Count == 0 ? "NULL" : ParameterList("o", orphanInboxes.Count);

        var inboxes = new List<Guid>();
        await using (var lockInboxes = Cmd(
            $"""
            SELECT i.run_id FROM backwave.agent_inboxes i
            WHERE i.run_id IN (
                SELECT {RunOf("w.workflow_id")} FROM backwave.workflows w
                WHERE w.workflow_id IN ({candidateIds})
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id)
                UNION ALL
                SELECT c.run_id FROM backwave.agent_inboxes c
                WHERE c.run_id IN ({orphanIds})
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = c.run_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = c.run_id))
            FOR UPDATE SKIP LOCKED
            """,
            connection, transaction))
        {
            AddIdList(lockInboxes, "c", candidates);
            AddIdList(lockInboxes, "o", orphanInboxes);
            await using var reader = (OracleDataReader)await lockInboxes.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                inboxes.Add(ReadGuid(reader, 0));
            }
        }
        var taken = inboxes.Count == 0 ? "NULL" : ParameterList("run", inboxes.Count);

        var locked = new List<Guid>();
        await using (var lockEmpty = Cmd(
            $"""
            SELECT w.workflow_id FROM backwave.workflows w
            WHERE w.workflow_id IN (
                SELECT workflow_id FROM (
                    SELECT c.workflow_id, {RunOf("c.workflow_id")} AS run_id FROM backwave.workflows c
                    WHERE c.workflow_id IN ({candidateIds})
                      AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = c.workflow_id)) r
                WHERE r.run_id IN ({taken}) OR NOT EXISTS (SELECT 1 FROM backwave.agent_inboxes i WHERE i.run_id = r.run_id))
              AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id)
            FOR UPDATE SKIP LOCKED
            """,
            connection, transaction))
        {
            AddIdList(lockEmpty, "c", candidates);
            AddIdList(lockEmpty, "run", inboxes);
            await using var reader = (OracleDataReader)await lockEmpty.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                locked.Add(ReadGuid(reader, 0));
            }
        }

        var empty = new List<Guid>();
        foreach (var slice in locked.Chunk(MaxInListIds))
        {
            await using var check = Cmd(
                $"""
                SELECT r.workflow_id FROM (
                    SELECT w.workflow_id, {RunOf("w.workflow_id")} AS run_id FROM backwave.workflows w
                    WHERE w.workflow_id IN ({ParameterList("w", slice.Length)})
                      AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.workflow_id = w.workflow_id)) r
                WHERE r.run_id IN ({taken}) OR NOT EXISTS (SELECT 1 FROM backwave.agent_inboxes i WHERE i.run_id = r.run_id)
                """,
                connection, transaction);
            AddIdList(check, "w", slice);
            AddIdList(check, "run", inboxes);
            await using var reader = (OracleDataReader)await check.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                empty.Add(ReadGuid(reader, 0));
            }
        }

        var orphaned = new List<Guid>();
        foreach (var slice in purgedOutsideWorkflows.Union(budgetOwners).Union(reservationOwners).Chunk(MaxInListIds))
        {
            var owners = ParameterList("b", slice.Length);
            await using var findOrphaned = Cmd(
                $"""
                SELECT b.workflow_id FROM backwave.agent_budgets b
                WHERE b.workflow_id IN ({owners})
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = b.workflow_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = b.workflow_id)
                UNION
                SELECT r.workflow_id FROM backwave.agent_budget_reservations r
                WHERE r.workflow_id IN ({owners}) AND r.reservation_state <> 0
                  AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = r.workflow_id)
                  AND NOT EXISTS (SELECT 1 FROM backwave.jobs j WHERE j.job_id = r.workflow_id)
                """,
                connection, transaction);
            AddIdList(findOrphaned, "b", slice);
            await using var reader = (OracleDataReader)await findOrphaned.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                orphaned.Add(ReadGuid(reader, 0));
            }
        }
        if (empty.Count + orphaned.Count > 0)
        {
            await PurgeSegmentBudgetsAsync(connection, transaction, [.. empty, .. orphaned], cancellationToken).ConfigureAwait(false);
        }

        foreach (var slice in empty.Chunk(MaxInListIds))
        {
            // The taken keys are checked before the workflows rows go, against the rows of every other workflow.
            var ids = ParameterList("w", slice.Length);
            await using var prune = Cmd(
                $"""
                BEGIN
                    DELETE FROM backwave.agent_taken_keys t
                    WHERE t.run_id IN (
                            SELECT a.run_id FROM backwave.agent_run_attributes a WHERE a.workflow_id IN ({ids}) AND a.run_id IS NOT NULL
                            UNION
                            SELECT s.run_id FROM backwave.agent_signals s WHERE s.workflow_id IN ({ids}))
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a
                                      WHERE a.run_id = t.run_id AND a.workflow_id NOT IN ({ids}))
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_signals s WHERE s.run_id = t.run_id AND s.workflow_id NOT IN ({ids}));
                    DELETE FROM backwave.agent_runs u
                    WHERE u.run_id IN (
                            SELECT a.run_id FROM backwave.agent_run_attributes a WHERE a.workflow_id IN ({ids}) AND a.run_id IS NOT NULL)
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a
                                      WHERE a.run_id = u.run_id AND a.workflow_id NOT IN ({ids}));
                    DELETE FROM backwave.workflows WHERE workflow_id IN ({ids});
                END;
                """,
                connection, transaction);
            AddIdList(prune, "w", slice);
            await prune.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (inboxes.Count > 0)
        {
            await using var dropInboxes = Cmd(
                $"""
                BEGIN
                    DELETE FROM backwave.agent_taken_keys t
                    WHERE t.run_id IN ({taken})
                      AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = t.run_id)
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = t.run_id)
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_signals s WHERE s.run_id = t.run_id);
                    DELETE FROM backwave.agent_inboxes i
                    WHERE i.run_id IN ({taken})
                      AND NOT EXISTS (SELECT 1 FROM backwave.workflows w WHERE w.workflow_id = i.run_id)
                      AND NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes a WHERE a.run_id = i.run_id);
                END;
                """,
                connection, transaction);
            AddIdList(dropInboxes, "run", inboxes);
            await dropInboxes.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await FailpointAsync("workflow-prune", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _pruneFrom = next;
    }
    // The keys the prune sweep's next windows start from, as one immutable reference, so a concurrent call never
    // reads a torn pair. A lost update between two calls only moves a window again or once less.
    private PruneWindow _pruneFrom = PruneWindow.Start;

    // The purge's and the prune's batch. Every id list the prune binds is an IN list, and the inbox rows it takes come
    // to at most two batches, so half of one list's bound keeps each list under it.
    private int PruneBatch => Math.Min(options.Bounds.MaxPurgeBatch, MaxInListIds / 2);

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

    // Without INDEX_ASC the optimizer may hash the whole index for the DISTINCT and sort it, so ROWNUM stops no scan.
    internal const string BudgetOwnersWindowSql =
        "SELECT workflow_id FROM (SELECT /*+ INDEX_ASC(b ix_bw_agent_budgets_workflow) */ DISTINCT b.workflow_id FROM backwave.agent_budgets b WHERE b.workflow_id >= :keyFrom ORDER BY b.workflow_id) WHERE ROWNUM <= :keyCount";

    internal const string ReservationOwnersWindowSql =
        "SELECT workflow_id FROM (SELECT /*+ INDEX_ASC(r ix_bw_agent_budget_reservations_workflow) */ DISTINCT r.workflow_id FROM backwave.agent_budget_reservations r WHERE r.workflow_id >= :keyFrom ORDER BY r.workflow_id) WHERE ROWNUM <= :keyCount";

    private async Task<List<Guid>> ReadKeysFromAsync(
        string sql, Guid keyFrom, int keyCount, OracleConnection connection, OracleTransaction transaction,
        CancellationToken cancellationToken)
    {
        var keys = new List<Guid>();
        await using var command = Cmd(sql, connection, transaction);
        command.Parameters.Add(Raw("keyFrom", keyFrom));
        command.Parameters.Add(Int("keyCount", keyCount));
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(ReadGuid(reader, 0));
        }
        return keys;
    }

    // ── §5.13 Observer-delivery capability ────────────────────────────────────────
    //
    // The leaderless, at-least-once walk of the Transition Log, mirroring the In-Memory reference. The
    // same claim/lease spine as job claiming: the Observer's row in backwave.observers is held under FOR
    // UPDATE for the whole claim/report transaction, so exactly one node advances a given Observer's
    // cursor at a time. The global Position lives on job_transitions; the per-(Observer, Position) attempt/
    // resolution bookkeeping lives in backwave.observer_deliveries.

    /// <inheritdoc/>
    public async ValueTask<ObserverClaim> ClaimObserverDeliveriesAsync(
        ObserverClaimRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // Ensure the row exists, then lock it: the lock is what gives single delivery while staying
        // leaderless - concurrent claimers of one Observer serialize on FOR UPDATE, not a leader election.
        await using (var ensure = Cmd(
            "INSERT INTO backwave.observers (observer_id) SELECT :id FROM dual " +
            "WHERE NOT EXISTS (SELECT 1 FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY'))",
            connection, transaction))
        {
            ensure.Parameters.Add(Str("id", request.ObserverId));
            try
            {
                await ensure.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OracleException exception) when (IsDuplicate(exception))
            {
                // Two claimers of a brand-new Observer race the unlocked NOT EXISTS; the loser hits the PK.
                // The row now exists, so swallow and fall through to lock it.
            }
        }

        long cursor;
        string? leaseOwner;
        DateTimeOffset? leaseExpiry;
        bool resolvedAboveCursor;
        await using (var locked = Cmd(
            "SELECT cursor_pos, lease_owner, lease_expiry, CASE WHEN EXISTS (SELECT 1 FROM backwave.observer_deliveries d " +
            "WHERE NLSSORT(d.observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND d.resolution <> 0) THEN 1 ELSE 0 END " +
            "FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') FOR UPDATE",
            connection, transaction))
        {
            locked.Parameters.Add(Str("id", request.ObserverId));
            await using var reader = (OracleDataReader)await locked.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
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
            leaseExpiry = reader.IsDBNull(2) ? null : ReadTstz(reader, 2);
            resolvedAboveCursor = reader.GetInt32(3) == 1;
        }

        // Remember the subscription so cursor advance (on report) can tell matching rows from the ones this
        // Observer ignores. Run config - set every claim, never changes within a run. An empty state set
        // renders to '' which Oracle stores as NULL; the read maps it back.
        var states = request.States.Select(s => (int)s).ToArray();
        await using (var sub = Cmd(
            "UPDATE backwave.observers SET sub_states = :states, sub_wire_name = :wire, sub_queue = :queue " +
            "WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')",
            connection, transaction))
        {
            sub.Parameters.Add(Str("id", request.ObserverId));
            sub.Parameters.Add(StrN("states", string.Join(',', states)));
            sub.Parameters.Add(StrN("wire", request.WireName));
            sub.Parameters.Add(StrN("queue", request.Queue));
            await sub.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // A live Lease held by a different worker means that node is delivering - back off.
        if (leaseOwner is { } held
            && !string.Equals(held, request.WorkerId, StringComparison.Ordinal)
            && leaseExpiry > request.Now)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ObserverClaim.None(request.ObserverId);
        }

        // Matching rows after the cursor, in Position order, not yet resolved. The head-of-line block (a
        // Pending row still in its backoff window) is detected in the loop below, not in SQL. The scan keeps the
        // catch-all filters: split per filter, the texts with no filter or only a wire filter walk the position
        // index on 23ai, about 30 times the reads of the shared plan.
        var candidates = new List<ObserverClaimedDelivery>();
        await using (var scan = Cmd(
            $"""
            SELECT t.position, t.job_id, t.ordinal, j.wire_name, j.queue, t.state, t.attempt,
                   t.recorded_at, t.failure_detail, d.delivery_attempt, d.next_attempt_at
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            LEFT JOIN backwave.observer_deliveries d ON NLSSORT(d.observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND d.position = t.position
            WHERE t.position > :cursor
              AND t.state IN ({StatesInClause(states)})
              AND (:wire IS NULL OR NLSSORT(j.wire_name, 'NLS_SORT=BINARY') = NLSSORT(:wire, 'NLS_SORT=BINARY'))
              AND (:queue IS NULL OR NLSSORT(j.queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY'))
              AND (d.resolution IS NULL OR d.resolution = 0)
            ORDER BY t.position
            FETCH FIRST :take ROWS ONLY
            """,
            connection, transaction))
        {
            scan.Parameters.Add(Str("id", request.ObserverId));
            scan.Parameters.Add(Long("cursor", cursor));
            scan.Parameters.Add(StrN("wire", request.WireName));
            scan.Parameters.Add(StrN("queue", request.Queue));
            scan.Parameters.Add(Int("take", Math.Max(0, request.MaxRows)));
            await using var reader = await ExecuteLobReaderAsync(scan, options.Bounds.MaxFailureDetailBytes, LobFetchWindowRows, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var nextAttemptAt = reader.IsDBNull(10) ? (DateTimeOffset?)null : ReadTstz(reader, 10);
                // Head-of-line: a row still in its backoff window holds the cursor - claim nothing past it,
                // so in-order-per-Observer falls out of the single moving cursor.
                if (nextAttemptAt is { } next && next > request.Now)
                {
                    break;
                }
                var priorAttempt = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
                candidates.Add(new ObserverClaimedDelivery(
                    reader.GetInt64(0), ReadGuid(reader, 1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
                    ReadState(reader, 5), reader.GetInt32(6), ReadTstz(reader, 7),
                    ReadTextOrNull(reader, 8), priorAttempt + 1)); // the claim starts a delivery Attempt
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
                MERGE INTO backwave.observer_deliveries t
                USING (SELECT :id AS observer_id, :pos AS position FROM dual) s
                ON (NLSSORT(t.observer_id, 'NLS_SORT=BINARY') = NLSSORT(s.observer_id, 'NLS_SORT=BINARY') AND t.position = s.position)
                WHEN MATCHED THEN UPDATE SET delivery_attempt = :attempt, resolution = 0, next_attempt_at = NULL
                WHEN NOT MATCHED THEN INSERT (observer_id, position, delivery_attempt, resolution, next_attempt_at)
                    VALUES (:id, :pos, :attempt, 0, NULL)
                """,
                connection, transaction);
            upsert.Parameters.Add(Str("id", request.ObserverId));
            upsert.Parameters.Add(Long("pos", delivery.Position));
            upsert.Parameters.Add(Int("attempt", delivery.DeliveryAttempt));
            await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var lease = Cmd(
            "UPDATE backwave.observers SET lease_owner = :worker, lease_expiry = :expiry WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')",
            connection, transaction))
        {
            lease.Parameters.Add(Str("id", request.ObserverId));
            lease.Parameters.Add(Str("worker", request.WorkerId));
            lease.Parameters.Add(Tstz("expiry", request.Now + request.LeaseDuration));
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
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        long cursor = 0;
        string? leaseOwner = null;
        DateTimeOffset? leaseExpiry = null;
        int[] states = [];
        string? wireName = null;
        string? queue = null;
        bool found;
        await using (var locked = Cmd(
            "SELECT cursor_pos, lease_owner, lease_expiry, sub_states, sub_wire_name, sub_queue " +
            "FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') FOR UPDATE",
            connection, transaction))
        {
            locked.Parameters.Add(Str("id", report.ObserverId));
            await using var reader = (OracleDataReader)await locked.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            found = await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
            if (found)
            {
                cursor = reader.GetInt64(0);
                leaseOwner = reader.IsDBNull(1) ? null : reader.GetString(1);
                leaseExpiry = reader.IsDBNull(2) ? null : ReadTstz(reader, 2);
                states = ParseStates(reader.IsDBNull(3) ? string.Empty : reader.GetString(3));
                wireName = reader.IsDBNull(4) ? null : reader.GetString(4);
                queue = reader.IsDBNull(5) ? null : reader.GetString(5);
            }
        }

        if (!found)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ObserverReportOutcome.UnknownObserver; // nothing claimed, nothing to resolve
        }

        // Fence: only the live claim-Lease holder may resolve deliveries and advance the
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
                "UPDATE backwave.observer_deliveries SET resolution = :resolution, next_attempt_at = :next " +
                "WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND position = :pos",
                connection, transaction);
            resolve.Parameters.Add(Str("id", report.ObserverId));
            resolve.Parameters.Add(Long("pos", outcome.Position));
            resolve.Parameters.Add(Int("resolution", resolution));
            resolve.Parameters.Add(TstzN("next",
                outcome.Disposition == ObserverDeliveryDisposition.Retry ? outcome.NextAttemptAt : null));
            await resolve.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await AdvanceObserverCursorAsync(
            connection, transaction, report.ObserverId, cursor, states, wireName, queue, report.Now, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ObserverReportOutcome.Applied;
    }

    /// <summary>
    /// Sweeps the cursor forward over the contiguous prefix of resolved matching rows - and over every
    /// non-matching row, which needs no delivery - stopping at the first matching row still Pending (the
    /// head-of-line block), and never past the Commit Horizon. A dead-lettered row is recorded loudly as
    /// the cursor passes it. The set-based analogue of the In-Memory reference's row-by-row sweep; the
    /// caller holds the row lock.
    /// </summary>
    private async Task AdvanceObserverCursorAsync(
        OracleConnection connection, OracleTransaction transaction, string observerId, long cursor,
        int[] states, string? wireName, string? queue, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await AdvanceCommitHorizonAsync(connection, transaction, ObserverLogHorizon, cancellationToken).ConfigureAwait(false)
            is not { } horizon)
        {
            return;
        }

        // The first matching row after the cursor still unresolved - the cursor cannot pass it.
        long? block;
        var subscription = SubscriptionFilterOnJobsAliasJ(wireName, queue, out var subscriptionParameters);
        await using (var blockCommand = Cmd(
            $"""
            SELECT MIN(t.position)
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            LEFT JOIN backwave.observer_deliveries d ON NLSSORT(d.observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND d.position = t.position
            WHERE t.position > :cursor AND t.position <= :horizon
              AND t.state IN ({StatesInClause(states)})
              {subscription}
              AND (d.resolution IS NULL OR d.resolution = 0)
            """,
            connection, transaction))
        {
            blockCommand.Parameters.Add(Str("id", observerId));
            blockCommand.Parameters.Add(Long("cursor", cursor));
            blockCommand.Parameters.Add(Long("horizon", horizon));
            blockCommand.Parameters.AddRange(subscriptionParameters);
            var result = await blockCommand.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
            block = result is null or DBNull ? null : Convert.ToInt64(result);
        }

        // The cursor sweeps to the last Position before the block (or to the Commit Horizon if nothing blocks).
        long? newCursor;
        await using (var advance = Cmd(
            "SELECT MAX(position) FROM backwave.job_transitions WHERE position > :cursor AND position <= :horizon AND (:block IS NULL OR position < :block)",
            connection, transaction))
        {
            advance.Parameters.Add(Long("cursor", cursor));
            advance.Parameters.Add(Long("horizon", horizon));
            advance.Parameters.Add(LongN("block", block));
            var result = await advance.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
            newCursor = result is null or DBNull ? null : Convert.ToInt64(result);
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
            return; // nothing to sweep - the block (or the absence of new rows) holds the cursor
        }

        // Record dead-lettered rows the cursor is about to pass - loudly, never silently dropped.
        await using (var deadLetter = Cmd(
            """
            INSERT INTO backwave.observer_dead_letters
                (observer_id, position, job_id, ordinal, state, attempt, delivery_attempts, dead_lettered_at)
            SELECT :id, t.position, t.job_id, t.ordinal, t.state, t.attempt, d.delivery_attempt, :now
            FROM backwave.job_transitions t
            JOIN backwave.observer_deliveries d ON NLSSORT(d.observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND d.position = t.position
            WHERE t.position > :cursor AND t.position <= :target AND d.resolution = 2
              AND NOT EXISTS (
                  SELECT 1 FROM backwave.observer_dead_letters x WHERE NLSSORT(x.observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND x.position = t.position)
            """,
            connection, transaction))
        {
            deadLetter.Parameters.Add(Str("id", observerId));
            deadLetter.Parameters.Add(Long("cursor", cursor));
            deadLetter.Parameters.Add(Long("target", target));
            deadLetter.Parameters.Add(Tstz("now", now));
            await deadLetter.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        // The swept rows are all resolved now - drop their in-flight bookkeeping.
        await using (var sweep = Cmd(
            "DELETE FROM backwave.observer_deliveries WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') AND position <= :target",
            connection, transaction))
        {
            sweep.Parameters.Add(Str("id", observerId));
            sweep.Parameters.Add(Long("target", target));
            await sweep.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var move = Cmd(
            "UPDATE backwave.observers SET cursor_pos = :target WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')",
            connection, transaction))
        {
            move.Parameters.Add(Str("id", observerId));
            move.Parameters.Add(Long("target", target));
            var moved = await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            if (moved != 1)
            {
                // Counted, not thrown, for the same reason the regression check above is: the fail-soft
                // observer pump swallows the throw and re-polls, so the only effect would be to abort
                // this report's write once per poll.
                Invariant.Degrade(
                    _logger, InvariantTrigger.UnexpectedAffectedRowCount,
                    $"Moving the cursor of observer '{observerId}' affected {moved} rows; the row is locked FOR UPDATE by this transaction, so exactly 1 is the only possible count.");
            }
        }
    }

    private static readonly CommitHorizonLog ObserverLogHorizon = new(
        "observer_log_horizon", "SELECT COALESCE(MAX(position), 0) FROM backwave.job_transitions", "observer_log_epoch_free");

    // A commit horizon: its one row, the query that reads the highest visible position of the log it covers,
    // and the function that probes an epoch's registration locks.
    private sealed record CommitHorizonLog(string Row, string MaxPosition, string EpochFree)
    {
        // Each statement reads its own snapshot, so P is fixed before a probe runs.
        public string Step { get; } =
            $"""
            DECLARE
                locked_epoch     NUMBER;
                locked_candidate NUMBER;
                locked_horizon   NUMBER;
            BEGIN
                BEGIN
                    SELECT epoch, candidate_pos, horizon_pos INTO locked_epoch, locked_candidate, locked_horizon
                    FROM backwave.{Row}
                    WHERE id = 1
                    FOR UPDATE SKIP LOCKED;
                EXCEPTION
                    WHEN NO_DATA_FOUND THEN
                        locked_epoch := NULL;
                END;
                :epoch := locked_epoch;
                IF locked_epoch IS NULL THEN
                    SELECT MAX(horizon_pos) INTO :horizon FROM backwave.{Row} WHERE id = 1;
                ELSE
                    :candidate := locked_candidate;
                    :horizon := locked_horizon;
                    SELECT ({MaxPosition}) INTO :max_position FROM dual;
                    :previous_free := backwave.{EpochFree}(1 - locked_epoch);
                    :current_free := backwave.{EpochFree}(locked_epoch);
                END IF;
            END;
            """;

        public string Write { get; } =
            $"UPDATE backwave.{Row} SET epoch = :epoch, candidate_pos = :candidate, horizon_pos = :horizon WHERE id = 1";
    }

    private async Task<long?> AdvanceCommitHorizonAsync(
        OracleConnection connection, OracleTransaction transaction, CommitHorizonLog log, CancellationToken cancellationToken)
    {
        var epoch = OutLong("epoch");
        var candidate = OutLong("candidate");
        var horizon = OutLong("horizon");
        var maxPosition = OutLong("max_position");
        var previousFree = OutLong("previous_free");
        var currentFree = OutLong("current_free");
        await using (var step = Cmd(log.Step, connection, transaction))
        {
            step.Parameters.AddRange(new[] { epoch, candidate, horizon, maxPosition, previousFree, currentFree });
            await step.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (OutValue(epoch) is not { } lockedEpoch)
        {
            if (OutValue(horizon) is { } committed)
            {
                return committed;
            }
            Invariant.Degrade(
                _logger, InvariantTrigger.GuaranteedRowAbsent,
                $"The commit horizon row of {log.Row} is missing; the schema migration seeds it and nothing deletes it.");
            return null;
        }

        var state = new CommitHorizon((int)lockedEpoch, OutValue(candidate), OutValue(horizon)!.Value);
        var next = state.Advance(OutValue(maxPosition)!.Value, OutValue(previousFree) == 1, OutValue(currentFree) == 1);
        if (next != state)
        {
            await using var write = Cmd(log.Write, connection, transaction);
            write.Parameters.Add(Int("epoch", next.Epoch));
            write.Parameters.Add(LongN("candidate", next.Candidate));
            write.Parameters.Add(Long("horizon", next.Horizon));
            await write.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        return next.Horizon;
    }

    /// <summary>Renders a JobState int list as a SQL IN body; an empty subscription matches nothing.</summary>
    private static string StatesInClause(int[] states) => states.Length == 0 ? "NULL" : string.Join(',', states);

    // The catch-all (:x IS NULL OR NLSSORT(col) = NLSSORT(:x)) form keeps the 23ai optimizer from seeking
    // IX_BW_JOBS_LEASED_QUEUE. Oracle binds '' as NULL, so an empty filter matches every row.
    private static string SubscriptionFilterOnJobsAliasJ(string? wireName, string? queue, out OracleParameter[] parameters)
    {
        var conditions = new List<string>();
        var bound = new List<OracleParameter>();
        if (!string.IsNullOrEmpty(wireName))
        {
            conditions.Add("AND NLSSORT(j.wire_name, 'NLS_SORT=BINARY') = NLSSORT(:wire, 'NLS_SORT=BINARY')");
            bound.Add(Str("wire", wireName));
        }
        if (!string.IsNullOrEmpty(queue))
        {
            conditions.Add("AND NLSSORT(j.queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY')");
            bound.Add(Str("queue", queue));
        }
        parameters = [.. bound];
        return string.Join(' ', conditions);
    }

    private static int[] ParseStates(string states) => states.Length == 0
        ? []
        : states.Split(',').Select(int.Parse).ToArray();

    /// <inheritdoc/>
    public async ValueTask<long> GetObserverCursorAsync(string observerId, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd(
            "SELECT cursor_pos FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')", connection);
        command.Parameters.Add(Str("id", observerId));
        var result = await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? -1L : Convert.ToInt64(result);
    }

    /// <inheritdoc/>
    public async ValueTask<ObserverLag> GetObserverLagAsync(
        ObserverLagRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        var states = request.States.Select(s => (int)s).ToArray();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // Subscription-aware backlog: matching transitions the durable cursor has not advanced past. The
        // cursor is -1 when the observer has never delivered, so every matching row counts. The cur CTE
        // needs a FROM dual for the scalar-subquery projection. The cursor is unknown when the plan is made,
        // so the catch-all filters stay: 23ai splits them into a queue-index branch, which a split text
        // loses to a scan of every transition after a cursor far behind. COLLATE BINARY keeps the
        // comparison binary under any NLS_COMP without blocking that split, which NLSSORT does.
        await using var command = Cmd(
            $"""
            WITH cur AS (
                SELECT NVL((SELECT cursor_pos FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')), -1) AS pos FROM dual
            )
            SELECT c.pos, agg.cnt, agg.oldest
            FROM cur c
            CROSS JOIN (
                SELECT COUNT(t.position) AS cnt, MIN(t.recorded_at) AS oldest
                FROM backwave.job_transitions t
                JOIN backwave.jobs j ON j.job_id = t.job_id
                WHERE t.position > (SELECT pos FROM cur)
                  AND t.state IN ({StatesInClause(states)})
                  AND (:wire IS NULL OR j.wire_name = :wire COLLATE BINARY)
                  AND (:queue IS NULL OR j.queue = :queue COLLATE BINARY)
            ) agg
            """,
            connection);
        command.Parameters.Add(Str("id", request.ObserverId));
        command.Parameters.Add(StrN("wire", request.WireName));
        command.Parameters.Add(StrN("queue", request.Queue));

        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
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
        var oldest = reader.IsDBNull(2) ? (DateTimeOffset?)null : ReadTstz(reader, 2);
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
            FROM backwave.observer_dead_letters WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY') ORDER BY position
            """,
            connection);
        command.Parameters.Add(Str("id", observerId));

        var records = new List<ObserverDeadLetterRecord>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new ObserverDeadLetterRecord(
                reader.GetInt64(0), ReadGuid(reader, 1), reader.GetInt64(2), ReadState(reader, 3),
                reader.GetInt32(4), reader.GetInt32(5), ReadTstz(reader, 6)));
        }
        return records;
    }

    /// <inheritdoc/>
    public async ValueTask WritePumpStatusesAsync(
        IReadOnlyList<PumpStatus> statuses, DateTimeOffset reapBefore, int maxReap,
        CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Two writes for one worker id can race, as when a stopping process writes while its loop write is
        // in flight, and Oracle's MERGE raises ORA-00001 when two sessions insert one key at once. The
        // loser runs the MERGE again: the rerun matches the winner's row and keeps the newer write.
        if (statuses.Count > 0)
        {
            await using var upsert = Cmd(
                """
                MERGE INTO backwave.pumps p
                USING (SELECT :worker_id AS worker_id FROM dual) s ON (NLSSORT(p.worker_id, 'NLS_SORT=BINARY') = NLSSORT(s.worker_id, 'NLS_SORT=BINARY'))
                WHEN MATCHED THEN UPDATE SET
                    p.worker_group = :worker_group,
                    p.state = :state,
                    p.fault_type = :fault_type,
                    p.invariant_trigger = :invariant_trigger,
                    p.reported_at = :reported_at,
                    p.report_interval_ms = :report_interval_ms
                    WHERE p.reported_at <= :reported_at
                WHEN NOT MATCHED THEN INSERT
                    (worker_id, worker_group, state, fault_type, invariant_trigger, reported_at, report_interval_ms)
                VALUES
                    (:worker_id, :worker_group, :state, :fault_type, :invariant_trigger, :reported_at, :report_interval_ms)
                """,
                connection);
            upsert.ArrayBindCount = statuses.Count;
            upsert.Parameters.Add(new OracleParameter("worker_id", OracleDbType.Varchar2)
            {
                Value = statuses.Select(s => s.WorkerId).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("worker_group", OracleDbType.Varchar2)
            {
                Value = statuses.Select(s => s.WorkerGroup).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("state", OracleDbType.Int32)
            {
                Value = statuses.Select(s => (int)s.State).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("fault_type", OracleDbType.Varchar2)
            {
                Value = statuses.Select(s => s.FaultType).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("invariant_trigger", OracleDbType.Varchar2)
            {
                Value = statuses.Select(s => s.Trigger?.ToString()).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("reported_at", OracleDbType.TimeStampTZ)
            {
                Value = statuses.Select(s => ToTstz(s.ReportedAt)).ToArray(),
            });
            upsert.Parameters.Add(new OracleParameter("report_interval_ms", OracleDbType.Int64)
            {
                Value = statuses.Select(s => (long)s.ReportInterval.TotalMilliseconds).ToArray(),
            });
            try
            {
                await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OracleException exception) when (IsDuplicate(exception))
            {
                await upsert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using var reap = Cmd(
            """
            DELETE FROM backwave.pumps WHERE ROWID IN (
                SELECT ROWID FROM backwave.pumps WHERE reported_at < :reap_before
                ORDER BY reported_at FETCH FIRST :max_reap ROWS ONLY)
            """,
            connection);
        reap.Parameters.Add(Tstz("reap_before", reapBefore));
        reap.Parameters.Add(Int("max_reap", maxReap));
        await reap.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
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
        await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = (PumpState)reader.GetInt32(2);
            statuses.Add(new PumpStatus
            {
                WorkerId = reader.GetString(0),
                WorkerGroup = reader.GetString(1),
                State = Enum.IsDefined(state) ? state : PumpState.Unknown,
                FaultType = reader.IsDBNull(3) ? null : reader.GetString(3),
                Trigger = reader.IsDBNull(4) ? null : ReadKnownTriggerOrNull(reader.GetString(4)),
                ReportedAt = ReadTstz(reader, 5),
                ReportInterval = TimeSpan.FromMilliseconds(reader.GetInt64(6)),
            });
        }
        return statuses;
    }

    private static InvariantTrigger? ReadKnownTriggerOrNull(string name)
        => Enum.IsDefined(typeof(InvariantTrigger), name) ? Enum.Parse<InvariantTrigger>(name) : null;

    // ── row mapping ───────────────────────────────────────────────────────────────

    // The jobs columns in reader order. job_mode and sequence are plain identifiers here (SqlServer needs
    // [sequence]/mode); Oracle has no reserved-word clash for these, and the schema names the mode column
    // job_mode to steer clear of MODE.
    private const string JobColumns =
        "job_id, wire_name, payload, queue, state, due_time, attempt, lease_owner, lease_expiry, " +
        "cancel_requested, terminal_at, terminal_cause, schedule_id, parents_remaining, job_mode, trace_context, " +
        "sequence, workflow_id, retry_cause";

    private static JobRecord ReadJob(OracleDataReader reader)
    {
        var storedState = reader.GetInt32(4);
        if (!Enum.IsDefined((JobState)storedState))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"Job {ReadGuid(reader, 0)} stores state {storedState}, which is not a defined JobState.");
        }
        var storedMode = reader.GetInt32(14);
        if (!Enum.IsDefined((DependencyMode)storedMode))
        {
            throw Invariant.Halt(
                InvariantTrigger.UndefinedEnumValueStored,
                $"Job {ReadGuid(reader, 0)} stores dependency mode {storedMode}, which is not a defined DependencyMode.");
        }
        return new()
        {
            JobId = ReadGuid(reader, 0),
            WireName = reader.GetString(1),
            Payload = ReadBytes(reader, 2),
            Queue = reader.GetString(3),
            State = (JobState)storedState,
            DueTime = ReadTstz(reader, 5),
            Attempt = reader.GetInt32(6),
            LeaseOwner = reader.IsDBNull(7) ? null : reader.GetString(7),
            LeaseExpiry = reader.IsDBNull(8) ? null : ReadTstz(reader, 8),
            CancelRequested = reader.GetInt32(9) != 0,
            TerminalAt = reader.IsDBNull(10) ? null : ReadTstz(reader, 10),
            TerminalCause = ReadTextOrNull(reader, 11),
            ScheduleId = reader.IsDBNull(12) ? null : reader.GetString(12),
            ParentsRemaining = reader.GetInt32(13),
            Mode = (DependencyMode)storedMode,
            TraceContext = reader.IsDBNull(15) ? null : reader.GetString(15),
            Sequence = reader.GetInt64(16),
            WorkflowId = reader.IsDBNull(17) ? null : ReadGuid(reader, 17),
            RetryCause = ReadRetryCause(reader, 18),
        };
    }

    // The retry cause is nullable (no cause is NULL, never a number), and a stored number outside the
    // enum surfaces as the named violation, the same as an undefined state.
    private static RetryCause? ReadRetryCause(OracleDataReader reader, int ordinal)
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
                $"Job {ReadGuid(reader, 0)} stores retry cause {storedCause}, which is not a defined RetryCause.");
        }
        return (RetryCause)storedCause;
    }

    // ── Job Tags ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Inserts Tag sets into job_tags within the caller's transaction, one statement for the whole batch.
    /// Tags are already a set upstream (JobTags collapses duplicates), and the insert is
    /// idempotent-by-construction: IGNORE_ROW_ON_DUPKEY_INDEX skips a row whose (job_id, key, value)
    /// already exists instead of raising, so a duplicate converges to the existing row - including
    /// against a concurrent writer holding that key uncommitted, which the insert waits behind and then
    /// converges on. A Label's key is the empty-string sentinel; Oracle folds an empty string to NULL,
    /// and key/value are NOT NULL primary-key columns, so an empty key or value is encoded to a CHR(1)
    /// sentinel on write and decoded back on read.
    /// </summary>
    private async Task InsertTagsAsync(
        OracleConnection connection, OracleTransaction transaction,
        IReadOnlyList<(Guid JobId, JobTags Tags)> rows, CancellationToken cancellationToken)
    {
        // Distinct across the WHOLE payload, not just within one job's set. A report batch may name the
        // same job twice, and both entries contribute their tag delta, so one (job_id, key, value) can
        // reach this list more than once. The anti-join below cannot catch that: the insert reads the
        // table as it stood before the statement, so a repeat inside the payload is invisible to it and
        // would land on the primary key.
        var payloadRows = new List<TagRow>();
        var seen = new HashSet<TagRow>();
        foreach (var (jobId, tags) in rows)
        {
            var jobHex = Convert.ToHexString(jobId.ToByteArray());
            foreach (var tag in tags)
            {
                var candidate = new TagRow(jobHex, EncodeTag(tag.Key), EncodeTag(tag.Value));
                if (seen.Add(candidate))
                {
                    payloadRows.Add(candidate);
                }
            }
        }
        if (payloadRows.Count == 0)
        {
            return;
        }

        // A Tag is being written on THIS process, so latch the tags-in-use signal: every later claim
        // now hydrates without waiting for the periodic probe to notice.
        _tagsInUse = true;

        // Two filters, because neither alone is enough. NOT EXISTS removes every duplicate this
        // transaction can SEE, which is the ordinary case - re-reporting a tag a job already carries -
        // and it removes it without depending on a hint. The hint is left as the arbiter for the one
        // case the anti-join cannot serialize: a concurrent writer holding the same key uncommitted,
        // which both statements pass and one then loses on. Restoring the anti-join matters more here
        // than it did per row, because a raised ORA-00001 now fails the WHOLE batch rather than one tag,
        // and a hint that fails to resolve is dropped by Oracle in silence.
        //
        // The hint names the table unqualified: Oracle resolves a hint against the table name in the
        // statement, not against its owner, so this holds under a custom schema too.
        await using var insert = Cmd(
            """
            INSERT /*+ IGNORE_ROW_ON_DUPKEY_INDEX(job_tags (job_id, key, value)) */
            INTO backwave.job_tags (job_id, key, value)
            SELECT HEXTORAW(d.job_hex), d.tag_key, d.tag_value
            FROM JSON_TABLE(:payload, '$[*]' COLUMNS (
                     job_hex VARCHAR2(32) PATH '$.JobHex',
                     tag_key VARCHAR2(1024) PATH '$.Key',
                     tag_value VARCHAR2(1024) PATH '$.Value')) d
            WHERE NOT EXISTS (
                SELECT 1 FROM backwave.job_tags t
                WHERE t.job_id = HEXTORAW(d.job_hex) AND NLSSORT(t.key, 'NLS_SORT=BINARY') = NLSSORT(d.tag_key, 'NLS_SORT=BINARY')
                  AND NLSSORT(t.value, 'NLS_SORT=BINARY') = NLSSORT(d.tag_value, 'NLS_SORT=BINARY'))
            """,
            connection, transaction);
        insert.Parameters.Add(Clob("payload", JsonSerializer.Serialize(payloadRows)));
        await insert.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The set-valued disposition rows for the lease sweep's two MERGE statements. JobHex is the job id in
    // the same byte order every other bind uses (Guid.ToByteArray), because JSON has no RAW literal.
    private sealed record RescheduleRow(string JobHex, string? Due);

    private sealed record EndRow(string JobHex, int State, string Cause);

    // The set-valued id row for the statements whose only payload is a job id, serialized the same way.
    private sealed record IdRow(string JobHex);

    // The set-valued tag row for the batch INSERT, serialized to JSON and unpacked by JSON_TABLE. Key
    // and Value are already encoded, so the empty-string sentinel never reaches Oracle as a NULL.
    private sealed record TagRow(string JobHex, string Key, string Value);

    // Reads the Tags for a batch of jobs in one round-trip (job_id IN (...)) - never N+1. Reconstructs each
    // set with the empty-key => Label discriminator, decoding the CHR(1) sentinel back to empty. Jobs with
    // no Tags are simply absent from the map. A workflow read hydrates every member, and a workflow's
    // member set has no ceiling, so the ids go through in slices under the IN-list limit; a batch of
    // 1,000 or fewer is one slice, as before.
    private async Task<Dictionary<Guid, JobTags>> HydrateTagsAsync(
        OracleConnection connection, IReadOnlyList<Guid> jobIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, JobTags>();
        foreach (var slice in jobIds.Chunk(MaxInListIds))
        {
            await using var command = Cmd(
                $"SELECT job_id, key, value FROM backwave.job_tags WHERE job_id IN ({ParameterList("id", slice.Length)})",
                connection);
            AddIdList(command, "id", slice);
            await using var reader = (OracleDataReader)await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                var jobId = ReadGuid(reader, 0);
                var key = DecodeTag(reader.GetString(1));
                var value = DecodeTag(reader.GetString(2));
                var tag = key.Length == 0 ? JobTag.Label(value) : JobTag.Keyed(key, value);
                result[jobId] = (result.TryGetValue(jobId, out var existing) ? existing : JobTags.Empty).With(tag);
            }
        }
        return result;
    }

    /// <summary>Returns the jobs with their Tags hydrated in one batched read (never N+1).</summary>
    private async Task<IReadOnlyList<JobRecord>> WithTagsAsync(
        OracleConnection connection, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
        {
            return jobs;
        }
        var tags = await HydrateTagsAsync(connection, [.. jobs.Select(j => j.JobId)], cancellationToken)
            .ConfigureAwait(false);
        return [.. jobs.Select(j => j with { Tags = tags.TryGetValue(j.JobId, out var set) ? set : JobTags.Empty })];
    }

    // Oracle stores an empty string as NULL, but key/value are NOT NULL PK columns, so an empty Tag key or
    // value (a Label carries an empty key) is stored as the CHR(1) control character and decoded back.
    private static string EncodeTag(string value) => value.Length == 0 ? "\u0001" : value;

    private static string DecodeTag(string value) => value == "\u0001" ? string.Empty : value;

    // A nullable text: null stays null, and "" takes the CHR(1) encoding of a tag, so the two stay apart on
    // read-back.
    private static string? EncodeText(string? value) => value is null ? null : EncodeTag(value);

    private const int MaxInListIds = 1_000; // ORA-01795: maximum number of expressions in a list.

    // An insert-or-lock loop goes round again when another transaction inserts the row first. Under SERIALIZABLE a
    // row that committed after the snapshot is invisible to the SELECT and still fails the INSERT, so each loop gives
    // up after a few tries instead of spinning while it holds its locks.
    private const int InsertOrLockTries = 5;
    private const string InsertOrLockExhausted =
        "RAISE_APPLICATION_ERROR(-20017, 'A row that this call creates or locks cannot be locked. The call needs a READ COMMITTED transaction.');";

    // ":p0, :p1, ..." - ODP.NET has no array parameters; AddIdList rejects a list past MaxInListIds.
    private static string ParameterList(string prefix, int count)
        => string.Join(", ", Enumerable.Range(0, count).Select(i => $":{prefix}{i}"));

    private static string BinaryParameterList(string prefix, int count)
        => string.Join(", ", Enumerable.Range(0, count).Select(i => $"NLSSORT(:{prefix}{i}, 'NLS_SORT=BINARY')"));

    private static void AddIdList(OracleCommand command, string prefix, IReadOnlyList<Guid> ids)
    {
        if (ids.Count > MaxInListIds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ids), ids.Count, $"An IN list of {ids.Count} ids passes the Oracle limit of {MaxInListIds} expressions.");
        }
        for (var i = 0; i < ids.Count; i++)
        {
            command.Parameters.Add(Raw($"{prefix}{i}", ids[i]));
        }
    }

    private static IReadOnlyList<DateTimeOffset> ParseSkippedTicks(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(e => e.GetDateTimeOffset())];
    }

    private static string RenderSkippedTicks(IReadOnlyList<DateTimeOffset> ticks)
        => "[" + string.Join(",", ticks.Select(t => $"\"{t.ToUniversalTime():O}\"")) + "]";

    // ── §8 Wake-Up Hints ────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<IAsyncDisposable> SubscribeAsync(
        Action<string> onHint, CancellationToken cancellationToken = default)
    {
        if (!options.EnableWakeUpHints)
        {
            // Feature off: hand back a no-op so the pump subscribes to nothing and stays on the poll
            // interval, exactly as an adapter that does not implement IWakeUpHintSource would.
            return Task.FromResult<IAsyncDisposable>(NoopSubscription.Instance);
        }
        var subscription = new HintSubscription(options.ConnectionString, _schema.HintAlertName, onHint, _logger);
        subscription.Start();
        return Task.FromResult<IAsyncDisposable>(subscription);
    }

    private sealed class NoopSubscription : IAsyncDisposable
    {
        public static readonly NoopSubscription Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // A dedicated DBMS_ALERT waiting session, the Oracle analog to the Postgres LISTEN connection. Channel
    // loss is a latency event, never a correctness event: the loop reconnects forever until
    // disposed, and while it is down polling carries everything at the poll interval. It logs the first
    // fault after a healthy registration, so a missing EXECUTE grant is visible without flooding the log.
    private sealed class HintSubscription(
        string connectionString, string alertName, Action<string> onHint, ILogger logger) : IAsyncDisposable
    {
        // Named bound: how long a dead hint channel waits before it redials.
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

        // The dispose bound for the waiter. A cancellation token does NOT break a parked DBMS_ALERT.WAITONE:
        // ODP.NET surfaces ORA-01013 only after the server-side wait ends, so this timeout, not the token, is
        // what lets DisposeAsync return. Keep it small - one idle round-trip per second per waiting pump is
        // the price of a prompt shutdown.
        private const int WaitTimeoutSeconds = 1;

        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        private bool _faultLogged;

        public void Start() => _loop = RunAsync(_stop.Token);

        private async Task RunAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                OracleConnection? connection = null;
                try
                {
                    connection = new OracleConnection(connectionString);
                    await connection.OpenAsync(token).ConfigureAwait(false);
                    await RegisterAsync(connection, token).ConfigureAwait(false);
                    // A healthy registration re-arms the one-shot fault log for the next outage.
                    _faultLogged = false;
                    while (!token.IsCancellationRequested)
                    {
                        var (status, message) = await WaitOneAsync(connection, token).ConfigureAwait(false);
                        // status 0 is an alert (message is the Queue); status 1 is the WAITONE timeout.
                        if (status == 0 && !string.IsNullOrEmpty(message))
                        {
                            onHint(message);
                        }
                    }
                }
                catch (Exception exception)
                {
                    // Cancellation can surface as OperationCanceledException or as an Oracle break
                    // (ORA-01013) on the parked WAITONE; either way, a requested stop ends the loop.
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }
                    if (!_faultLogged)
                    {
                        _faultLogged = true;
                        BackWaveLog.WakeHintChannelUnavailable(logger, "oracle", exception);
                    }
                    try
                    {
                        await Task.Delay(ReconnectDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
                finally
                {
                    if (connection is not null)
                    {
                        try
                        {
                            await connection.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // A dead connection on the way down is nothing to act on.
                        }
                    }
                }
            }
        }

        private async Task RegisterAsync(OracleConnection connection, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "BEGIN DBMS_ALERT.REGISTER(:name); END;";
            command.BindByName = true;
            command.Parameters.Add(new OracleParameter("name", OracleDbType.Varchar2) { Value = alertName });
            // uncounted round trip: the pump owns this session for the process lifetime and registers on
            // it once, on its own task. It is nobody's operation, so counting it would charge whichever
            // operation happened to be in flight for a statement it never asked for.
            await OracleRoundTrips.Cancellable(command.ExecuteNonQueryAsync(token), token).ConfigureAwait(false);
        }

        private async Task<(int Status, string Message)> WaitOneAsync(
            OracleConnection connection, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "BEGIN DBMS_ALERT.WAITONE(:name, :msg, :status, :timeout); END;";
            command.BindByName = true;
            command.Parameters.Add(new OracleParameter("name", OracleDbType.Varchar2) { Value = alertName });
            var message = new OracleParameter("msg", OracleDbType.Varchar2, 1800)
            {
                Direction = System.Data.ParameterDirection.Output,
            };
            command.Parameters.Add(message);
            var status = new OracleParameter("status", OracleDbType.Int32)
            {
                Direction = System.Data.ParameterDirection.Output,
            };
            command.Parameters.Add(status);
            command.Parameters.Add(new OracleParameter("timeout", OracleDbType.Int32) { Value = WaitTimeoutSeconds });
            // uncounted round trip: this statement parks on DBMS_ALERT.WAITONE for the whole wait window
            // rather than making a trip and returning. It is a blocked session, not a cost any operation
            // pays, and it belongs to the pump's task rather than to any operation being measured.
            await OracleRoundTrips.Cancellable(command.ExecuteNonQueryAsync(token), token).ConfigureAwait(false);

            var statusCode = ((OracleDecimal)status.Value).ToInt32();
            var payload = message.Value is OracleString text && !text.IsNull ? text.Value : string.Empty;
            return (statusCode, payload);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
                // The loop ends on cancellation; any exception on the way down is part of shutdown.
            }
            _stop.Dispose();
        }
    }

    // ── parameter and reader helpers ──────────────────────────────────────────────
    //
    // Every parameter is bound by name (Cmd sets BindByName), so a distinct :name that recurs in a
    // statement is added once and reused. Guids map to RAW(16) via ToByteArray; DateTimeOffset maps to
    // TIMESTAMP WITH TIME ZONE normalized to UTC (stored with a +00:00 zone), read back with
    // GetOracleTimeStampTZ so the offset survives - ExecuteScalar/GetDateTime would drop it.

    private static OracleParameter Raw(string name, Guid value)
        => new(name, OracleDbType.Raw) { Size = 16, Value = value.ToByteArray() };

    private static OracleParameter RawN(string name, Guid? value)
        => new(name, OracleDbType.Raw) { Size = 16, Value = value.HasValue ? value.Value.ToByteArray() : (object)DBNull.Value };

    private static OracleParameter Str(string name, string value)
        => new(name, OracleDbType.Varchar2) { Value = value };

    private static OracleParameter StrN(string name, string? value)
        => new(name, OracleDbType.Varchar2) { Value = (object?)value ?? DBNull.Value };

    private static OracleParameter Clob(string name, string? value)
        => new(name, OracleDbType.Clob) { Value = (object?)value ?? DBNull.Value };

    private static OracleParameter Blob(string name, ReadOnlyMemory<byte> value)
        => new(name, OracleDbType.Blob) { Value = value.ToArray() };

    // The array-bound forms of the two binds above, for a statement run under ArrayBindCount. Size is the
    // cap on ONE element rather than on the array, which is why the RAW form still declares 16.
    private static OracleParameter RawArray(string name, IReadOnlyList<Guid> values)
        => new(name, OracleDbType.Raw) { Size = 16, Value = values.Select(value => value.ToByteArray()).ToArray() };

    private static OracleParameter BlobArray(string name, IReadOnlyList<ReadOnlyMemory<byte>> values)
        => new(name, OracleDbType.Blob) { Value = values.Select(value => value.ToArray()).ToArray() };

    // PL/SQL index-by tables, so one block can lock rows one statement at a time in the order of the array.
    private static OracleParameter RawTable(string name, IReadOnlyList<Guid> values) => new(name, OracleDbType.Raw)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => value.ToByteArray()).ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => 16)],
    };

    private static OracleParameter StrTable(string name, IReadOnlyList<string> values, int maxLength) => new(name, OracleDbType.Varchar2)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => maxLength)],
    };

    private static OracleParameter IntTable(string name, IReadOnlyList<int> values) => new(name, OracleDbType.Int32)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.ToArray(),
        Size = values.Count,
    };

    // Index-by tables whose elements may be null: a null element is bound as NULL.
    private static OracleParameter LongNTable(string name, IReadOnlyList<long?> values) => new(name, OracleDbType.Int64)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => (object?)value ?? DBNull.Value).ToArray(),
        Size = values.Count,
        ArrayBindStatus = [.. values.Select(value => value is null ? OracleParameterStatus.NullInsert : OracleParameterStatus.Success)],
    };

    private static OracleParameter RawNTable(string name, IReadOnlyList<Guid?> values) => new(name, OracleDbType.Raw)
    {
        CollectionType = OracleCollectionType.PLSQLAssociativeArray,
        Value = values.Select(value => (object?)value?.ToByteArray() ?? DBNull.Value).ToArray(),
        Size = values.Count,
        ArrayBindSize = [.. values.Select(_ => 16)],
        ArrayBindStatus = [.. values.Select(value => value is null ? OracleParameterStatus.NullInsert : OracleParameterStatus.Success)],
    };

    private static OracleParameter Int(string name, int value)
        => new(name, OracleDbType.Int32) { Value = value };

    private static OracleParameter IntN(string name, int? value)
        => new(name, OracleDbType.Int32) { Value = (object?)value ?? DBNull.Value };

    private static OracleParameter Long(string name, long value)
        => new(name, OracleDbType.Int64) { Value = value };

    private static OracleParameter LongN(string name, long? value)
        => new(name, OracleDbType.Int64) { Value = (object?)value ?? DBNull.Value };

    // An OUT bind for a RETURNING clause. ODP.NET hands the value back as an OracleDecimal.
    private static OracleParameter OutLong(string name)
        => new(name, OracleDbType.Int64) { Direction = ParameterDirection.Output };

    // The value an OUT bind came back with, or null when the statement left it NULL.
    private static long? OutValue(OracleParameter parameter)
        => parameter.Value is OracleDecimal { IsNull: false } value ? value.ToInt64() : null;

    private static OracleParameter Tstz(string name, DateTimeOffset value)
        => new(name, OracleDbType.TimeStampTZ) { Value = ToTstz(value) };

    private static OracleParameter TstzN(string name, DateTimeOffset? value)
        => new(name, OracleDbType.TimeStampTZ) { Value = value is { } instant ? ToTstz(instant) : (object)DBNull.Value };

    // Normalize to UTC and hand ODP.NET an Unspecified-kind DateTime with an explicit +00:00 zone; the
    // constructor rejects a UTC-kind DateTime, and DateTimeOffset.DateTime is always Unspecified.
    private static OracleTimeStampTZ ToTstz(DateTimeOffset value)
        => new(value.ToUniversalTime().DateTime, "+00:00");

    // An Agents instant, stored as UTC ticks.
    private static DateTimeOffset Instant(long utcTicks) => new(utcTicks, TimeSpan.Zero);

    private static Guid ReadGuid(OracleDataReader reader, int ordinal)
        => new(reader.GetOracleBinary(ordinal).Value);

    private static DateTimeOffset ReadTstz(OracleDataReader reader, int ordinal)
    {
        var timestamp = reader.GetOracleTimeStampTZ(ordinal);
        return new DateTimeOffset(timestamp.Value, timestamp.GetTimeZoneOffset());
    }

    // Every read of a state column an out-of-band write can reach goes through here: a value outside the
    // enum surfaces as the named violation, never as a cast that hands the caller an undefined JobState.
    private static JobState ReadState(OracleDataReader reader, int ordinal)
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

    // The two LOB read helpers, and the only places the adapter pulls a LOB value across the wire. Both
    // are counted, and both count only what the wire cost: a value the reader's command prefetched came
    // in the row and is free, while one over the prefetch size left a locator behind and costs a further
    // round trip. Route every BLOB and CLOB column through these - a bare GetString on a CLOB column
    // reads the same locator without being counted, and the count would lie.
    private static byte[] ReadBytes(OracleDataReader reader, int ordinal)
    {
        using var blob = reader.GetOracleBlob(ordinal);
        var value = blob.Value;
        OracleRoundTrips.CountLobRead(reader, value.Length);
        return value;
    }

    private static string ReadText(OracleDataReader reader, int ordinal)
    {
        var value = reader.GetString(ordinal);
        OracleRoundTrips.CountLobRead(reader, value.Length);
        return value;
    }

    // A NULL CLOB costs nothing: there is no locator to follow, so the null branch is not a LOB read.
    private static string? ReadTextOrNull(OracleDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : ReadText(reader, ordinal);
}
