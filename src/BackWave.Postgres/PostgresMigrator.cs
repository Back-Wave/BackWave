using System.Reflection;
using BackWave.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BackWave.Postgres;

/// <summary>
/// Applies the Postgres job-store schema and verifies its version. Use this to provision or
/// upgrade the schema yourself as an explicit deployment step — the alternative to the store's
/// opt-in auto-migrate. The schema scripts are versioned and idempotent, so re-running
/// <see cref="MigrateAsync(NpgsqlDataSource, CancellationToken)"/> against an up-to-date database is a
/// no-op. When a whole fleet cold-boots with auto-migrate on, migration is coordinated so exactly one
/// Node applies a script at a time - the rest block, re-check, and skip the scripts already applied.
/// </summary>
public static class PostgresMigrator
{
    /// <summary>The schema version this build of the adapter requires.</summary>
    public const int ExpectedSchemaVersion = 12;

    // Reserved advisory-lock classid for migration coordination (ADR 0046). pg_advisory_xact_lock has
    // a two-int32 key space that is DISJOINT from the single-bigint per-queue config lock (issue 0193),
    // so a migration lock and a queue-claim lock can never collide. This constant is LOAD-BEARING and
    // must NEVER change: two binaries that disagreed on it could migrate the same schema concurrently
    // under different keys, defeating the coordination. objid = hashtext(folded schema name) keeps
    // independent schemas sharing one database from false-contending. Value is ASCII "BWM1" (BackWave
    // Migration v1).
    internal const int MigrationLockClassId = 0x42574D31;

    /// <summary>
    /// Applies, in version order, each schema script newer than the version the database is stamped at,
    /// creating or upgrading the job-store tables. Idempotent: safe to run on every deploy and harmless
    /// against an already-current database. It never lowers the stamped version: a database stamped at this
    /// version or past it, for example by a newer release during a rolling deploy, is left as it is. It runs
    /// only the scripts the database lacks, each in its own transaction, so a script locks only the tables it
    /// changes and lets them go when it commits. A script that runs again on tables that already have its
    /// columns and indexes, for example after a node of a release before 1.11.1 stamped the version back,
    /// changes nothing and takes no lock that a live node waits for. From schema 5 (BackWave 1.9) or later
    /// each script changes at most one table a node of the previous release writes, so the migration can run during a rolling deploy while those nodes keep working. From an older
    /// schema it can deadlock with live nodes: stop them before you migrate. Migration is coordinated across
    /// a cold-booting fleet: exactly one caller applies a script while the rest block, re-check, and skip the scripts
    /// already applied.
    /// Each script is atomic (all-or-nothing) and stamps its own version, so a migration that stops part
    /// way leaves the database at the last script it committed, and the next run goes on from there.
    /// </summary>
    /// <param name="dataSource">An open data source for the target database. Not disposed here.</param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    /// <returns>A task that completes once every script the database lacked has run.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task MigrateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
        => MigrateAsync(dataSource, SchemaRewriter.DefaultSchema, coordinate: true, cancellationToken);

    /// <summary>
    /// Applies, in version order, each schema script newer than the version the database is stamped at,
    /// under a custom schema, creating or upgrading the job-store tables. Use this when the store is
    /// configured with a non-default schema name so the out-of-band migration provisions the same schema
    /// the store expects. Idempotent: safe to run on every deploy and harmless against an already-current
    /// database. It never lowers the stamped version, with <paramref name="coordinate"/> on or off. From
    /// schema 5 (BackWave 1.9) or later it can run while nodes of the previous release keep working. From an
    /// older schema, stop the nodes before you migrate.
    /// </summary>
    /// <param name="dataSource">An open data source for the target database. Not disposed here.</param>
    /// <param name="schemaName">
    /// The schema to create the tables in — the same name the store is configured with. Must be a
    /// valid unqualified identifier (1–63 characters: a letter or underscore followed by letters,
    /// digits, or underscores); any other value is rejected.
    /// </param>
    /// <param name="coordinate">
    /// When <see langword="true"/> (the default), the migration runs under a transaction-scoped
    /// database lock so that when a whole fleet cold-boots at once, exactly one caller applies each
    /// script while the rest block, re-check, and skip the scripts already applied. Each script runs in its own transaction, so each
    /// script is atomic (all-or-nothing) and a stopped migration resumes from the last script it committed.
    /// Setting it to <see langword="false"/> runs the same scripts with no lock. It is a footgun: it restores
    /// the unguarded first-migration race (concurrent first-boot migrators can throw a duplicate-type error)
    /// and is safe only when the deployment already serializes migration itself (a single migration job, or
    /// one Node booting before the rest).
    /// </param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    /// <returns>A task that completes once every script the database lacked has run.</returns>
    /// <exception cref="ArgumentException"><paramref name="schemaName"/> is not a valid identifier.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task MigrateAsync(
        NpgsqlDataSource dataSource, string schemaName, bool coordinate = true,
        CancellationToken cancellationToken = default)
    {
        var rewriter = new SchemaRewriter(schemaName);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (!coordinate)
        {
            var current = await ReadDeployedVersionAsync(connection, transaction: null, rewriter, cancellationToken).ConfigureAwait(false);
            await ApplyScriptsAsync(connection, transaction: null, rewriter, current, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Check-before-lock (ADR 0046): an already-current schema skips the lock entirely, so the
        // migration lock is contended only during a genuine first-boot migration window.
        if (await ReadDeployedVersionAsync(connection, transaction: null, rewriter, cancellationToken).ConfigureAwait(false)
            >= ExpectedSchemaVersion)
        {
            return;
        }

        // Exactly one Node migrates at a time. pg_advisory_xact_lock is transaction-scoped, so it
        // auto-releases on commit/rollback/disconnect — no leak even if a migrator crashes mid-run —
        // and blocks every waiter (honoring the token, no artificial timeout) until it frees.
        //
        // Each script runs in a transaction of its own, under the lock. A script that waits for a table
        // then holds no lock from an earlier script, which is what keeps two scripts that each change a
        // table live nodes write from deadlocking with those nodes.
        //
        // NOTE (ADR 0046): a transaction-scoped lock structurally forbids non-transactional DDL. The
        // day a migration wants CREATE INDEX CONCURRENTLY or an online rebuild, that becomes a
        // per-script property (that script opts into a session-scoped lock), decided when it is written.
        var scripts = Scripts();
        for (var step = 0; step < scripts.Length; step++)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var lockCommand = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(@classid, hashtext(@schema))", connection, transaction))
            {
                lockCommand.Parameters.AddWithValue("classid", MigrationLockClassId);
                lockCommand.Parameters.AddWithValue("schema", rewriter.FoldedName);
                // uncounted round trip: taking the migration advisory lock is part of provisioning the
                // schema, not of any store operation. It runs at startup on the migrator's own
                // connection, before there is an operation in flight to charge it to.
                await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var deployed = await ReadDeployedVersionAsync(connection, transaction, rewriter, cancellationToken).ConfigureAwait(false);
            if (deployed >= ExpectedSchemaVersion)
            {
                // uncounted round trip: the commit that ends the migration transaction, uncounted for the
                // same reason as the statements inside it.
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            await ApplyScriptAsync(connection, transaction, rewriter, scripts[deployed], cancellationToken).ConfigureAwait(false);
            // uncounted round trip: the commit that ends this script's transaction.
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Skips the scripts at or below the deployed version, so a database a newer release stamped is never
    // stamped back down. CREATE INDEX IF NOT EXISTS takes a ShareLock and ALTER TABLE ... IF NOT EXISTS an
    // AccessExclusiveLock before they test IF NOT EXISTS, and on a table that live nodes read and then write
    // that pair deadlocks with them. So each script checks the catalog first, and a script that runs again
    // after an older node stamped the version back takes neither lock.
    private static async Task ApplyScriptsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, SchemaRewriter rewriter, int deployed,
        CancellationToken cancellationToken)
    {
        foreach (var script in Scripts().Skip(deployed))
        {
            await ApplyScriptAsync(connection, transaction, rewriter, script, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string[] Scripts() => [.. typeof(PostgresMigrator).Assembly.GetManifestResourceNames()
        .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
        .OrderBy(name => name, StringComparer.Ordinal)];

    private static async Task ApplyScriptAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, SchemaRewriter rewriter, string script,
        CancellationToken cancellationToken)
    {
        using var stream = typeof(PostgresMigrator).Assembly.GetManifestResourceStream(script)!;
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(rewriter.Rewrite(sql), connection, transaction);
        // uncounted round trip: migration runs once at startup, on its own connection, before any
        // store operation exists to charge it to. Its cost is a fixed price for provisioning the
        // schema rather than a per-operation cost, which is the only thing the budgets watch.
        await PostgresIsolation.AtReadCommitted(command).ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // The version the schema is stamped at, or 0 when it has no schema_version table or row. A stamp past
    // ExpectedSchemaVersion counts as current: re-running this build's scripts would stamp it back down
    // under the nodes that need it. Probes the catalog for the table WITHOUT raising: a missing-table
    // error inside the migration transaction would poison it (Postgres aborts a transaction on the first
    // error), so the in-lock re-read must never throw for a not-yet-created schema.
    //
    // to_regclass looks the name up with NoLock and never applies pending catalog invalidations, so it
    // can miss a schema committed while this transaction waited on the advisory lock. A pg_class query
    // reads through the statement's snapshot and sees it.
    private static async Task<int> ReadDeployedVersionAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, SchemaRewriter rewriter,
        CancellationToken cancellationToken)
    {
        await using (var probe = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = 'schema_version')
            """, connection, transaction))
        {
            probe.Parameters.AddWithValue("schema", rewriter.FoldedName);
            // uncounted round trip: the schema-current probe runs only inside MigrateAsync, on the
            // migrator's own connection and inside the migration transaction. No operation is measured
            // through it.
            if (await PostgresIsolation.AtReadCommitted(probe).ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return 0;
            }
        }

        await using var command = new NpgsqlCommand(
            rewriter.Rewrite("SELECT version FROM backwave.schema_version LIMIT 1"), connection, transaction);
        // uncounted round trip: the second half of the same deployed-version probe, on the migrator's
        // own connection inside the migration transaction.
        return await PostgresIsolation.AtReadCommitted(command).ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int deployed ? deployed : 0;
    }

    /// <summary>
    /// Checks that the database's deployed schema version satisfies the version this adapter build
    /// requires. The store calls this on first use and refuses to run on a missing or older schema, so
    /// version skew can never corrupt job state - call it yourself if you provision the schema out of
    /// band and want to fail fast before starting work. A newer schema is accepted, because every
    /// BackWave migration is additive: an older node keeps running through a rolling upgrade.
    /// </summary>
    /// <param name="dataSource">An open data source for the target database. Not disposed here.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the deployed version matches the required version.</returns>
    /// <exception cref="InvalidOperationException">
    /// The schema is missing (no tables found), or the deployed version is older than the version
    /// this adapter build requires.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task VerifySchemaVersionAsync(
        NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
        => VerifySchemaVersionAsync(dataSource, SchemaRewriter.DefaultSchema, cancellationToken);

    /// <summary>
    /// Checks the deployed schema version under a custom schema. Use this when the store is configured
    /// with a non-default schema name and you provision it out of band. Behaves exactly like the
    /// default-schema overload, but reads the version from the named schema.
    /// </summary>
    /// <param name="dataSource">An open data source for the target database. Not disposed here.</param>
    /// <param name="schemaName">
    /// The schema the tables live in — the same name the store is configured with. Must be a valid
    /// unqualified identifier (1–63 characters: a letter or underscore followed by letters, digits, or
    /// underscores); any other value is rejected.
    /// </param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the deployed version matches the required version.</returns>
    /// <exception cref="ArgumentException"><paramref name="schemaName"/> is not a valid identifier.</exception>
    /// <exception cref="InvalidOperationException">
    /// The schema is missing (no tables found), or the deployed version is older than the version
    /// this adapter build requires.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static Task VerifySchemaVersionAsync(
        NpgsqlDataSource dataSource, string schemaName, CancellationToken cancellationToken = default)
        => VerifySchemaVersionAsync(dataSource, schemaName, NullLogger.Instance, cancellationToken);

    // The store's entry point: the same check, with the store's logger to name a newer schema on.
    internal static async Task VerifySchemaVersionAsync(
        NpgsqlDataSource dataSource, string schemaName, ILogger logger, CancellationToken cancellationToken)
    {
        var rewriter = new SchemaRewriter(schemaName);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            rewriter.Rewrite("SELECT version FROM backwave.schema_version LIMIT 1"), connection);

        object? version;
        try
        {
            // uncounted round trip: the schema-version check is the one-time startup probe the budgets
            // already exclude by name, on a connection of its own that no operation is measured through.
            version = await PostgresIsolation.AtReadCommitted(command).ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw new InvalidOperationException(
                "BackWave schema not found. Apply the schema (or opt in to AutoMigrate) before starting work.",
                exception);
        }

        if (version is not int deployed || deployed < ExpectedSchemaVersion)
        {
            throw new InvalidOperationException(
                $"BackWave schema version mismatch: database has {version ?? "none"}, this adapter requires " +
                $"{ExpectedSchemaVersion}. Refusing to start — version skew must never corrupt job state.");
        }
        if (deployed > ExpectedSchemaVersion)
        {
            // The N-1 window of a rolling upgrade: a newer schema is additive by contract, so this older
            // build keeps running on it rather than fail-stopping every node the upgrade has not reached.
            BackWaveLog.SchemaNewerThanAdapter(logger, deployed, ExpectedSchemaVersion);
        }
    }
}
