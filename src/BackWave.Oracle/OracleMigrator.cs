using System.Diagnostics;
using BackWave.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle;

/// <summary>
/// Creates and upgrades the BackWave Oracle schema by running the adapter's versioned schema scripts.
/// The scripts are idempotent, so running them more than once is safe. This is the same work the adapter
/// does when auto-migration is enabled; call it directly from a deployment pipeline when you prefer to
/// control schema changes yourself. A migration returns at once when the database is already at this
/// adapter's version or past it. Otherwise it takes a lock on the <c>migration_lock</c> table, which it
/// creates in the schema when it is missing, so one node at a time runs the scripts. The other nodes wait
/// with no time limit until the lock is free or their token is cancelled. Nodes on a release before 1.11.1
/// do not take this lock. A migration uses two sessions, one that holds the lock and one that runs the scripts.
/// </summary>
public static class OracleMigrator
{
    /// <summary>The schema version this build of the adapter requires the database to be at.</summary>
    public const int ExpectedSchemaVersion = 10;

    internal static bool IsTransient(int number)
        => OracleFaultCodes.IsConnectivityFault(number) || OracleFaultCodes.IsSessionLimit(number)
           || OracleFaultCodes.IsDeadlock(number);

    /// <summary>
    /// Runs the schema scripts in version order when the schema is missing or older, bringing the database
    /// up to the version this adapter requires. Idempotent - a database at that version or past it is left as
    /// it is, so the run never lowers the stamped version, for example on a database a newer release stamped
    /// during a rolling deploy. Transient connection faults,
    /// session and process limits at logon (ORA-00018, ORA-00020, ORA-02391), and deadlocks (ORA-00060,
    /// ORA-04020) from a fleet cold-boot are retried internally with a bounded backoff; a fault that persists past those attempts propagates.
    /// </summary>
    /// <param name="connectionString">The ODP.NET connection string for the target database.</param>
    /// <param name="cancellationToken">Token to cancel the migration.</param>
    /// <returns>A task that completes once the schema is at this adapter's version or past it.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task MigrateAsync(string connectionString, CancellationToken cancellationToken = default)
        => MigrateAsync(connectionString, SchemaRewriter.DefaultSchema, coordinate: true, cancellationToken);

    /// <summary>
    /// Runs the schema scripts in version order under a custom schema when that schema is missing or older,
    /// bringing the database up to the version this adapter requires. Use this when the store is configured with a non-default schema name
    /// so the out-of-band migration provisions the same schema the store expects. Idempotent - safe to run
    /// against an already-current database. It never lowers the stamped version, with
    /// <paramref name="coordinate"/> on or off.
    /// </summary>
    /// <param name="connectionString">The ODP.NET connection string for the target database.</param>
    /// <param name="schemaName">
    /// The schema to create the tables in - the same name the store is configured with. Must be a valid
    /// unqualified identifier (1-128 characters: a letter or underscore followed by letters, digits, or
    /// underscores); any other value is rejected.
    /// </param>
    /// <param name="coordinate">
    /// When <see langword="true"/> (the default), a cold-booting fleet rides out the transient connection
    /// faults of a first-boot handshake storm, the session and process limits at logon (ORA-00018,
    /// ORA-00020, ORA-02391), and the deadlocks (ORA-00060, ORA-04020) of nodes that create
    /// the same object at once, with a bounded retry. Setting it to <see langword="false"/> runs the scripts
    /// once with no retry. The lock that lets one migration at a time run the scripts applies either way.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the migration.</param>
    /// <returns>A task that completes once the schema is at this adapter's version or past it.</returns>
    /// <exception cref="ArgumentException"><paramref name="schemaName"/> is not a valid identifier.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task MigrateAsync(
        string connectionString, string schemaName, bool coordinate = true,
        CancellationToken cancellationToken = default)
        => MigrateCoreAsync(connectionString, schemaName, coordinate, retryBudget: null, cancellationToken);

    // The time limit on the transient retry when the store migrates on first use. The store holds its
    // ready gate for the whole migration, so every other store call waits, and the pump migrates again on
    // its next poll anyway.
    internal static readonly TimeSpan StoreRetryBudget = TimeSpan.FromSeconds(5);

    // The migration itself. A null retry budget gives the full bounded attempts with no time limit, for a
    // caller that migrates once and has no next poll.
    internal static async Task MigrateCoreAsync(
        string connectionString, string schemaName, bool coordinate, TimeSpan? retryBudget,
        CancellationToken cancellationToken)
    {
        var rewriter = new SchemaRewriter(schemaName);

        if (!coordinate)
        {
            // Opt-out path: a fault here is a real failure to surface - no transient retry, unlike the
            // coordinated path below.
            await ApplyScriptsAsync(connectionString, rewriter, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Cold-boot resilience. When a whole fleet cold-boots at once, a booting node can hit TRANSIENT
        // listener/handshake faults it did nothing to cause. The schema scripts are idempotent, so
        // re-running them converges; ride out a bounded number of transient faults instead of crashing
        // startup. A retry budget bounds the retry by time as well, because a host that does not answer
        // costs a full connect timeout on each attempt. On exhaustion the last fault propagates (fail-stop
        // preserved).
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ApplyScriptsAsync(connectionString, rewriter, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OracleException exception) when (IsTransient(exception.Number)
                && ShouldRetry(attempt, Stopwatch.GetElapsedTime(started), retryBudget))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // True when a transient fault on this attempt gets another attempt.
    internal static bool ShouldRetry(int attempt, TimeSpan elapsed, TimeSpan? retryBudget)
    {
        const int maxAttempts = 8;
        return attempt < maxAttempts && (retryBudget is not { } budget || elapsed < budget);
    }

    // Lets one migrator at a time run the scripts. Nodes that create indexes on one table at once can deadlock
    // on Oracle's library cache, which ddl_lock_timeout does not bound and which Oracle 19c does not always
    // break. Every DDL statement commits, so the session that runs the scripts cannot hold a lock across
    // them: a second session holds this one until its transaction ends. It cannot be on schema_version,
    // which the scripts lock and write. DBMS_LOCK would need a grant that the schema user does not have.
    private const string TakeTurn =
        """
        DECLARE
            missing EXCEPTION;
            PRAGMA EXCEPTION_INIT(missing, -942);
            name_in_use EXCEPTION;
            PRAGMA EXCEPTION_INIT(name_in_use, -955);
        BEGIN
            BEGIN
                EXECUTE IMMEDIATE 'LOCK TABLE backwave.migration_lock IN EXCLUSIVE MODE WAIT 1';
            EXCEPTION
                WHEN missing THEN
                    BEGIN
                        EXECUTE IMMEDIATE 'CREATE TABLE backwave.migration_lock (unused NUMBER(1) NULL)';
                    EXCEPTION
                        WHEN name_in_use THEN NULL;
                    END;
                    EXECUTE IMMEDIATE 'LOCK TABLE backwave.migration_lock IN EXCLUSIVE MODE WAIT 1';
            END;
        END;
        """;

    // Waits for the lock in steps of one second, because ODP.NET does not cut a lock wait short on a cancel.
    private static async Task TakeTurnAsync(
        OracleConnection connection, SchemaRewriter rewriter, CancellationToken cancellationToken)
    {
        await using var take = connection.CreateCommand();
        take.CommandText = rewriter.Rewrite(TakeTurn);
        while (true)
        {
            try
            {
                // uncounted round trip: part of the one-time migration, like the scripts below.
                await OracleRoundTrips.Cancellable(take.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OracleException exception) when (exception.Number == 54) // the lock is still held
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    // True when the database is stamped at this adapter's version or past it, so no script has work to do.
    // MIN, because a second, older row is work for the first script.
    private static async Task<bool> IsCurrentAsync(
        OracleConnection connection, SchemaRewriter rewriter, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = rewriter.Rewrite("SELECT MIN(version) FROM backwave.schema_version");
        try
        {
            // uncounted round trip: part of the one-time migration, like the scripts below.
            var version = await OracleRoundTrips.Cancellable(command.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            return version is not (null or DBNull) && Convert.ToInt32(version) >= ExpectedSchemaVersion;
        }
        catch (OracleException exception) when (exception.Number == 942) // no schema yet
        {
            return false;
        }
    }

    // Runs every embedded schema script in version order. Each script is a single anonymous PL/SQL block
    // (guarded object-by-object), so one ExecuteNonQuery per script is correct and Oracle's implicit DDL
    // commit needs no explicit transaction.
    private static async Task ApplyScriptsAsync(
        string connectionString, SchemaRewriter rewriter, CancellationToken cancellationToken)
    {
        // Neither session goes back to the pool, so the lock and the DDL wait never reach a store connection.
        // Neither joins the caller's TransactionScope, which would refuse the lock's own transaction.
        var unpooled = new OracleConnectionStringBuilder(connectionString) { Pooling = false, Enlist = "false" };
        await using var turn = new OracleConnection(unpooled.ConnectionString);
        await turn.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (await IsCurrentAsync(turn, rewriter, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        await using var turnTransaction = turn.BeginTransaction();
        await TakeTurnAsync(turn, rewriter, cancellationToken).ConfigureAwait(false);
        // Another node can have migrated during the wait.
        if (await IsCurrentAsync(turn, rewriter, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // A later script alters a table that live workers write to during an upgrade, or that a node of an
        // older release, which does not take the lock above, still runs DDL on. DDL therefore waits for the
        // table lock instead of failing at once with ORA-00054.
        await using var connection = new OracleConnection(unpooled.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var wait = connection.CreateCommand())
        {
            wait.CommandText = "ALTER SESSION SET ddl_lock_timeout = 30";
            // uncounted round trip: part of the one-time migration, like the scripts below.
            await OracleRoundTrips.Cancellable(wait.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        var assembly = typeof(OracleMigrator).Assembly;
        var scripts = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal);

        foreach (var script in scripts)
        {
            await using var stream = assembly.GetManifestResourceStream(script)!;
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = rewriter.Rewrite(sql);
            // uncounted round trip: migration runs once at startup, on its own connection, before any
            // store operation exists to charge it to. Its cost is a fixed price for provisioning the
            // schema rather than a per-operation cost, which is the only thing the budgets watch.
            await OracleRoundTrips.Cancellable(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks that the database is at the schema version this adapter requires. A missing or older
    /// schema throws rather than letting the workers run against a schema they do not understand and risk
    /// corrupting job state. A newer schema is accepted, because every BackWave migration is additive:
    /// an older node keeps running through a rolling upgrade.
    /// </summary>
    /// <param name="connectionString">The ODP.NET connection string for the target database.</param>
    /// <param name="cancellationToken">Token to cancel the check.</param>
    /// <returns>A task that completes when the schema is confirmed current.</returns>
    /// <exception cref="InvalidOperationException">
    /// The BackWave schema is missing, or its version is older than the version this adapter requires.
    /// </exception>
    // Fail-stop on version skew: never run against an unknown schema.
    public static Task VerifySchemaVersionAsync(
        string connectionString, CancellationToken cancellationToken = default)
        => VerifySchemaVersionAsync(connectionString, SchemaRewriter.DefaultSchema, cancellationToken);

    /// <summary>
    /// Checks the deployed schema version under a custom schema. Use this when the store is configured
    /// with a non-default schema name and you provision it out of band. Behaves exactly like the
    /// default-schema overload, but reads the version from the named schema.
    /// </summary>
    /// <param name="connectionString">The ODP.NET connection string for the target database.</param>
    /// <param name="schemaName">
    /// The schema the tables live in - the same name the store is configured with. Must be a valid
    /// unqualified identifier (1-128 characters: a letter or underscore followed by letters, digits, or
    /// underscores); any other value is rejected.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the check.</param>
    /// <returns>A task that completes when the schema is confirmed current.</returns>
    /// <exception cref="ArgumentException"><paramref name="schemaName"/> is not a valid identifier.</exception>
    /// <exception cref="InvalidOperationException">
    /// The BackWave schema is missing, or its version is older than the version this adapter requires.
    /// </exception>
    public static Task VerifySchemaVersionAsync(
        string connectionString, string schemaName, CancellationToken cancellationToken = default)
        => VerifySchemaVersionAsync(connectionString, schemaName, NullLogger.Instance, cancellationToken);

    // The store's entry point: the same check, with the store's logger to name a newer schema on.
    internal static async Task VerifySchemaVersionAsync(
        string connectionString, string schemaName, ILogger logger, CancellationToken cancellationToken)
    {
        var rewriter = new SchemaRewriter(schemaName);
        await using var connection = new OracleConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = rewriter.Rewrite(
            "SELECT version FROM backwave.schema_version FETCH FIRST 1 ROW ONLY");

        object? version;
        try
        {
            // uncounted round trip: the schema-version check is the one-time startup probe the budgets
            // already exclude by name, on a connection of its own that no operation is measured through.
            version = await OracleRoundTrips.Cancellable(command.ExecuteScalarAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OracleException exception) when (exception.Number == 942) // table or view does not exist
        {
            throw new InvalidOperationException(
                "BackWave schema not found. Apply src/BackWave.Oracle/Schema/*.sql (or opt in to AutoMigrate).",
                exception);
        }

        // Oracle returns NUMBER as decimal; normalize before comparing to the expected version.
        var deployed = version is null ? (int?)null : Convert.ToInt32(version);
        if (deployed is null || deployed < ExpectedSchemaVersion)
        {
            throw new InvalidOperationException(
                $"BackWave schema version mismatch: database has {deployed?.ToString() ?? "none"}, this adapter " +
                $"requires {ExpectedSchemaVersion}. Fail-stopping the Worker Group - version skew must never " +
                "corrupt job state.");
        }
        if (deployed > ExpectedSchemaVersion)
        {
            // The N-1 window of a rolling upgrade: a newer schema is additive by contract, so this older
            // build keeps running on it rather than fail-stopping every node the upgrade has not reached.
            BackWaveLog.SchemaNewerThanAdapter(logger, deployed.Value, ExpectedSchemaVersion);
        }
    }
}
