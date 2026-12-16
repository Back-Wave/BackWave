using System.Reflection;
using System.Text.RegularExpressions;
using BackWave.Oracle;
using BackWave.Postgres;
using BackWave.Sqlite;
using BackWave.SqlServer;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Torture;

/// <summary>
/// One relational adapter under the in-place upgrade harness (issue 0202). Knows how to reset the
/// schema to empty, apply a PREFIX of the shipped schema scripts to reach an older version N-1,
/// run raw parameterized DDL/DML (for direct-SQL fixture population and the reserved-word quoting
/// each dialect needs), run the REAL production migration to current, and hand out a current-build
/// store for the live workload / drain / audit.
/// </summary>
internal interface IUpgradeStore : IAsyncDisposable
{
    string Name { get; }

    /// <summary>The version this adapter build migrates to — the top of the shipped script prefix.</summary>
    int CurrentVersion { get; }

    /// <summary>Reachability + create-database-if-missing. Throws with a hint when the docker service is down.</summary>
    ValueTask InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Drops every BackWave object so the next prior-version fixture starts from bare metal.</summary>
    ValueTask ResetSchemaAsync(CancellationToken cancellationToken);

    /// <summary>Applies schema scripts 0001..000{throughVersion} only — the real migrator's own enumeration, truncated.</summary>
    ValueTask PrefixMigrateAsync(int throughVersion, CancellationToken cancellationToken);

    /// <summary>Runs the REAL production migration (every script, idempotently) up to <see cref="CurrentVersion"/>.</summary>
    ValueTask MigrateToCurrentAsync(CancellationToken cancellationToken);

    /// <summary>The deployed schema version stamp (for a post-prefix sanity check).</summary>
    ValueTask<int> ReadSchemaVersionAsync(CancellationToken cancellationToken);

    /// <summary>Runs one parameterized statement. Placeholders are <c>@p0, @p1, …</c>; null becomes SQL NULL.</summary>
    ValueTask ExecuteAsync(string sql, object?[] parameters, CancellationToken cancellationToken);

    /// <summary>
    /// Appends one Transition Log row with the position a node at the database's current schema version
    /// would give it. The default leaves <c>position</c> to the schema's sequence default.
    /// </summary>
    ValueTask InsertTransitionAsync(
        Guid jobId, int ordinal, int state, int attempt, DateTimeOffset recordedAt, CancellationToken cancellationToken)
        => ExecuteAsync(
            "INSERT INTO backwave.job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail) " +
            "VALUES (@p0, @p1, @p2, @p3, @p4, @p5)",
            [jobId, (long)ordinal, recordedAt, state, attempt, null],
            cancellationToken);

    /// <summary>
    /// The first prior version whose fixture includes <paramref name="feature"/>. It must not be lower than
    /// the version that creates the feature's tables; <see cref="int.MaxValue"/> leaves it out of every prior
    /// version. The default is the gate set the Postgres run uses.
    /// </summary>
    int FirstVersionWith(FixtureFeature feature) => feature switch
    {
        FixtureFeature.QueuePauseAndAudit => 3,
        FixtureFeature.TransitionLog => 4,
        FixtureFeature.Observers => 5,
        FixtureFeature.Tags => 6,
        FixtureFeature.Workflows => 7,
        FixtureFeature.ObserverDeliveries or FixtureFeature.PumpStatus => int.MaxValue,
        _ => throw new ArgumentOutOfRangeException(nameof(feature)),
    };

    /// <summary>
    /// True when the harness checks this adapter's upgrade table by table: every table of the prior version
    /// holds a fixture row and keeps its row count across the migration, and the upgraded schema has the
    /// tables and the seeded rows of a fresh install.
    /// </summary>
    bool CountsTableRows => false;

    /// <summary>The row count of every BackWave table, by table name. Called only when <see cref="CountsTableRows"/>.</summary>
    ValueTask<IReadOnlyDictionary<string, long>> CountTableRowsAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException();

    /// <summary>Brackets an identifier for this dialect (SQL Server reserved words) — bare for Postgres.</summary>
    string Quote(string identifier);

    /// <summary>The jobs column the dependency mode lives in: <c>mode</c>, or <c>job_mode</c> where MODE is a reserved word.</summary>
    string JobModeColumn { get; }

    /// <summary>
    /// A tag key or value in the form this dialect stores it. A dialect that reads an empty string back as
    /// NULL stores a sentinel instead, the same one its store decodes; elsewhere the text is unchanged.
    /// </summary>
    string StoredTagText(string text);

    IJobStore CreateStore();

    /// <summary>
    /// Disposes every store handed out by <see cref="CreateStore"/> since the last release and frees
    /// their pooled connections. Called at the end of each prior-version iteration so the per-iteration
    /// fleets do not accumulate and exhaust the database's connection ceiling across the full sweep.
    /// </summary>
    ValueTask ReleaseStoresAsync();

    bool IsTransientFault(Exception exception);

    ValueTask<IReadOnlyList<TortureViolation>> RawAuditAsync(CancellationToken cancellationToken);
}

/// <summary>Shared enumeration of an adapter's embedded schema scripts, in the migrator's Ordinal order.</summary>
internal static class UpgradeScripts
{
    public static IReadOnlyList<string> Ordered(Assembly assembly)
        => assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    public static string Read(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed class PostgresUpgradeStore : IUpgradeStore
{
    private const string Database = "backwave_upgrade";

    private static readonly string BaseConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_POSTGRES_DSN")
        ?? "Host=localhost;Port=5499;Username=backwave;Password=backwave;Database=backwave_test";

    private static readonly string ConnectionString =
        new NpgsqlConnectionStringBuilder(BaseConnectionString) { Database = Database }.ConnectionString;

    private readonly List<PostgresJobStore> _stores = [];

    public string Name => "postgres";

    public int CurrentVersion => PostgresMigrator.ExpectedSchemaVersion;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var admin = NpgsqlDataSource.Create(BaseConnectionString);
            await using var exists = admin.CreateCommand($"SELECT 1 FROM pg_database WHERE datname = '{Database}'");
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
            {
                await using var create = admin.CreateCommand($"CREATE DATABASE {Database}");
                await create.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (NpgsqlException exception)
        {
            throw new InvalidOperationException(
                "Postgres is not reachable. Start it with: docker compose up -d postgres", exception);
        }
    }

    public async ValueTask ResetSchemaAsync(CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var drop = dataSource.CreateCommand("DROP SCHEMA IF EXISTS backwave CASCADE");
        await drop.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask PrefixMigrateAsync(int throughVersion, CancellationToken cancellationToken)
    {
        var assembly = typeof(PostgresMigrator).Assembly;
        var scripts = UpgradeScripts.Ordered(assembly).Take(throughVersion).ToList();
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var script in scripts)
        {
            await using var command = new NpgsqlCommand(UpgradeScripts.Read(assembly, script), connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async ValueTask MigrateToCurrentAsync(CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await PostgresMigrator.MigrateAsync(dataSource, cancellationToken);
    }

    public async ValueTask<int> ReadSchemaVersionAsync(CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand("SELECT version FROM backwave.schema_version LIMIT 1");
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async ValueTask ExecuteAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand(sql);
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.AddWithValue($"p{i}", parameters[i] ?? DBNull.Value);
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public string Quote(string identifier) => identifier;

    public string JobModeColumn => "mode";

    public string StoredTagText(string text) => text;

    public IJobStore CreateStore()
    {
        // Bound the pool and prune idle connections fast (as the conformance harness does) so a store
        // left pooled between operations releases its connections quickly rather than pinning the DB's
        // connection budget across the whole sweep.
        var bounded = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            MaxPoolSize = 4,
            ConnectionIdleLifetime = 1,
            ConnectionPruningInterval = 1,
        }.ConnectionString;
        var store = new PostgresJobStore(new PostgresStoreOptions { ConnectionString = bounded });
        _stores.Add(store);
        return store;
    }

    public async ValueTask ReleaseStoresAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _stores.Clear();
    }

    public bool IsTransientFault(Exception exception) => exception switch
    {
        PostgresException pg => pg.SqlState is "40001" or "40P01" or "55P03" or "53300" or "57P03",
        NpgsqlException npg => npg.IsTransient || npg.InnerException is TimeoutException or IOException,
        TimeoutException => true,
        _ => false,
    };

    public async ValueTask<IReadOnlyList<TortureViolation>> RawAuditAsync(CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        var violations = new List<TortureViolation>();
        await RelationalRawAudit.RunAsync(
            violations,
            async sql =>
            {
                await using var command = dataSource.CreateCommand(sql);
                return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
            });
        return violations;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }
    }
}

internal sealed class SqlServerUpgradeStore : IUpgradeStore
{
    private const string Database = "backwave_upgrade";

    private static readonly string MasterConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_SQLSERVER_MASTER_DSN")
        ?? "Server=localhost,14330;User Id=sa;Password=BackWave!Passw0rd;TrustServerCertificate=true;Database=master";

    private static readonly string ConnectionString =
        new SqlConnectionStringBuilder(MasterConnectionString) { InitialCatalog = Database }.ConnectionString;

    // Drops every BackWave object the catalog lists, foreign keys first so no table blocks the drop. Read from
    // the catalog, the reset needs no edit when a schema version adds a table.
    private const string ResetSql = """
        DECLARE @drop nvarchar(max);
        SELECT @drop = STRING_AGG(CAST(N'ALTER TABLE backwave.' + QUOTENAME(OBJECT_NAME(parent_object_id))
                                       + N' DROP CONSTRAINT ' + QUOTENAME(name) AS nvarchar(max)), N'; ')
        FROM sys.foreign_keys WHERE schema_id = SCHEMA_ID(N'backwave');
        IF @drop IS NOT NULL EXEC sp_executesql @drop;
        SELECT @drop = STRING_AGG(CAST(N'DROP TABLE backwave.' + QUOTENAME(name) AS nvarchar(max)), N'; ')
        FROM sys.tables WHERE schema_id = SCHEMA_ID(N'backwave');
        IF @drop IS NOT NULL EXEC sp_executesql @drop;
        SELECT @drop = STRING_AGG(CAST(N'DROP SEQUENCE backwave.' + QUOTENAME(name) AS nvarchar(max)), N'; ')
        FROM sys.sequences WHERE schema_id = SCHEMA_ID(N'backwave');
        IF @drop IS NOT NULL EXEC sp_executesql @drop;
        IF SCHEMA_ID(N'backwave') IS NOT NULL DROP SCHEMA backwave;
        """;

    private const string CountTableRowsSql = """
        DECLARE @count nvarchar(max);
        SELECT @count = STRING_AGG(CAST(N'SELECT ' + QUOTENAME(name, N'''') + N', COUNT_BIG(*) FROM backwave.'
                                        + QUOTENAME(name) AS nvarchar(max)), N' UNION ALL ')
        FROM sys.tables WHERE schema_id = SCHEMA_ID(N'backwave');
        IF @count IS NOT NULL EXEC sp_executesql @count;
        """;

    public string Name => "sqlserver";

    public int CurrentVersion => SqlServerMigrator.ExpectedSchemaVersion;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var master = new SqlConnection(MasterConnectionString);
            await master.OpenAsync(cancellationToken);
            await using var create = new SqlCommand($"IF DB_ID('{Database}') IS NULL CREATE DATABASE [{Database}]", master);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new InvalidOperationException(
                "SQL Server is not reachable. Start it with: docker compose up -d sqlserver", exception);
        }
    }

    public async ValueTask ResetSchemaAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(ResetSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask PrefixMigrateAsync(int throughVersion, CancellationToken cancellationToken)
    {
        var assembly = typeof(SqlServerMigrator).Assembly;
        var scripts = UpgradeScripts.Ordered(assembly).Take(throughVersion).ToList();
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        foreach (var script in scripts)
        {
            await using var command = new SqlCommand(UpgradeScripts.Read(assembly, script), connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public ValueTask MigrateToCurrentAsync(CancellationToken cancellationToken)
        => new(SqlServerMigrator.MigrateAsync(ConnectionString, cancellationToken));

    public async ValueTask<int> ReadSchemaVersionAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT TOP 1 version FROM backwave.schema_version", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async ValueTask ExecuteAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.AddWithValue($"@p{i}", parameters[i] ?? DBNull.Value);
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // v1 creates every fixture table but pumps, which v5 adds.
    public int FirstVersionWith(FixtureFeature feature) => feature == FixtureFeature.PumpStatus ? 5 : 1;

    public bool CountsTableRows => true;

    public async ValueTask<IReadOnlyDictionary<string, long>> CountTableRowsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(CountTableRowsSql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(reader.GetString(0), reader.GetInt64(1));
        }
        return rows;
    }

    public string Quote(string identifier) => $"[{identifier}]";

    public string JobModeColumn => "mode";

    public string StoredTagText(string text) => text;

    public IJobStore CreateStore() => new SqlServerJobStore(new SqlServerStoreOptions { ConnectionString = ConnectionString });

    public bool IsTransientFault(Exception exception) => exception switch
    {
        SqlException sql => sql.Errors.Cast<SqlError>().Any(e =>
            e.Number is 1205 or -2 or 121 or 233 or 10053 or 10054 or 10060 or 40197 or 40501 or 40613),
        TimeoutException => true,
        _ => false,
    };

    public async ValueTask<IReadOnlyList<TortureViolation>> RawAuditAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var violations = new List<TortureViolation>();
        await RelationalRawAudit.RunAsync(
            violations,
            async sql =>
            {
                await using var command = new SqlCommand(sql, connection);
                return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
            },
            tagColumns: "job_id, [key], [value]");
        return violations;
    }

    public ValueTask ReleaseStoresAsync()
    {
        // SQL Server stores share the process-wide SqlClient pool keyed by connection string; clearing
        // it frees the connections this iteration's fleet opened before the next iteration starts.
        SqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }
}

internal sealed class SqliteUpgradeStore : IUpgradeStore
{
    private readonly string _directory = Directory.CreateTempSubdirectory("backwave_upgrade_").FullName;
    private readonly List<SqliteJobStore> _stores = [];
    private int _fileNumber;

    private string ConnectionString => $"Data Source={Path.Combine(_directory, $"upgrade-{_fileNumber}.db")}";

    public string Name => "sqlite";

    public int CurrentVersion => SqliteMigrator.ExpectedSchemaVersion;

    public ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask ResetSchemaAsync(CancellationToken cancellationToken)
    {
        _fileNumber++;
        return ValueTask.CompletedTask;
    }

    public async ValueTask PrefixMigrateAsync(int throughVersion, CancellationToken cancellationToken)
    {
        var assembly = typeof(SqliteMigrator).Assembly;
        await using var connection = await OpenAsync(cancellationToken);
        await using (var wal = new SqliteCommand("PRAGMA journal_mode=WAL", connection))
        {
            await wal.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var script in UpgradeScripts.Ordered(assembly).Take(throughVersion))
        {
            await using var command = new SqliteCommand(UpgradeScripts.Read(assembly, script), connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public ValueTask MigrateToCurrentAsync(CancellationToken cancellationToken)
        => new(SqliteMigrator.MigrateAsync(ConnectionString, cancellationToken));

    public async ValueTask<int> ReadSchemaVersionAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("SELECT version FROM backwave_schema_version LIMIT 1", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async ValueTask ExecuteAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(sql.Replace("backwave.", "backwave_", StringComparison.Ordinal), connection);
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.AddWithValue($"@p{i}", parameters[i] switch
            {
                null => DBNull.Value,
                Guid id => id.ToString("D"),
                DateTimeOffset instant => instant.UtcTicks,
                var value => value,
            });
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // A v1 node numbered a transition one past the highest position in the log. From v2 a node bumps the
    // high-water mark that v2 seeds from that highest position.
    public async ValueTask InsertTransitionAsync(
        Guid jobId, int ordinal, int state, int attempt, DateTimeOffset recordedAt, CancellationToken cancellationToken)
    {
        var sql = await ReadSchemaVersionAsync(cancellationToken) < 2
            ? """
              INSERT INTO backwave_job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail, position)
              VALUES (@p0, @p1, @p2, @p3, @p4, NULL, (SELECT COALESCE(MAX(position), 0) + 1 FROM backwave_job_transitions))
              """
            : """
              UPDATE backwave_transition_position SET position = position + 1;
              INSERT INTO backwave_job_transitions (job_id, ordinal, recorded_at, state, attempt, failure_detail, position)
              VALUES (@p0, @p1, @p2, @p3, @p4, NULL, (SELECT position FROM backwave_transition_position))
              """;
        await ExecuteAsync(sql, [jobId, (long)ordinal, recordedAt, state, attempt], cancellationToken);
    }

    // The consolidated v1 already has every fixture table. This run leaves out the observer delivery and pump rows.
    public int FirstVersionWith(FixtureFeature feature)
        => feature is FixtureFeature.ObserverDeliveries or FixtureFeature.PumpStatus ? int.MaxValue : 1;

    public string Quote(string identifier) => $"\"{identifier}\"";

    public string JobModeColumn => "mode";

    public string StoredTagText(string text) => text;

    public IJobStore CreateStore()
    {
        var store = new SqliteJobStore(new SqliteStoreOptions { ConnectionString = ConnectionString });
        _stores.Add(store);
        return store;
    }

    public async ValueTask ReleaseStoresAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        _stores.Clear();
    }

    public bool IsTransientFault(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 5 or 6 } or TimeoutException)
            {
                return true;
            }
        }
        return false;
    }

    public async ValueTask<IReadOnlyList<TortureViolation>> RawAuditAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var violations = new List<TortureViolation>();
        async Task<long> ScalarAsync(string sql)
        {
            await using var command = new SqliteCommand(sql.Replace("backwave.", "backwave_", StringComparison.Ordinal), connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }
        await RelationalRawAudit.RunAsync(violations, ScalarAsync);

        // SQLite has no sequence, so the adapter numbers positions from a high-water mark that a migration
        // carries across. A mark wound back hands out positions the log already holds.
        var shared = await ScalarAsync("SELECT COUNT(*) - COUNT(DISTINCT position) FROM backwave.job_transitions");
        if (shared > 0)
        {
            violations.Add(new TortureViolation(
                TortureInvariant.DuplicateTransitionPosition,
                $"{shared} duplicate transition position(s): an Observer reads positions in order and skips each one."));
        }
        return violations;
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseStoresAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // Unpooled, so the harness's own connections never hold a file past their use.
    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}

internal sealed partial class OracleUpgradeStore : IUpgradeStore
{
    private const string Schema = "backwave_upgrade";

    private static readonly string BaseConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_DSN")
        ?? "User Id=backwave;Password=backwave;Data Source=localhost:15210/FREEPDB1;";

    private static readonly string SystemConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_SYSTEM_DSN")
        ?? new OracleConnectionStringBuilder(BaseConnectionString) { UserID = "SYSTEM", Password = "backwave" }.ConnectionString;

    private static readonly string ConnectionString =
        new OracleConnectionStringBuilder(BaseConnectionString) { UserID = Schema, Password = Schema }.ConnectionString;

    public string Name => "oracle";

    public int CurrentVersion => OracleMigrator.ExpectedSchemaVersion;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var admin = new OracleConnection(SystemConnectionString);
            await admin.OpenAsync(cancellationToken);
        }
        catch (OracleException exception)
        {
            throw new InvalidOperationException(
                "Oracle is not reachable. Start it with: docker compose up -d oracle", exception);
        }
    }

    public async ValueTask ResetSchemaAsync(CancellationToken cancellationToken)
    {
        // A pooled session of the previous iteration would block the drop (ORA-01940).
        OracleConnection.ClearAllPools();
        await using var admin = new OracleConnection(SystemConnectionString);
        await admin.OpenAsync(cancellationToken);
        await DropUserAsync(admin, cancellationToken);
        await AdminAsync(admin, $"CREATE USER {Schema} IDENTIFIED BY {Schema}", cancellationToken);
        await AdminAsync(admin, $"GRANT CONNECT, RESOURCE, UNLIMITED TABLESPACE TO {Schema}", cancellationToken);
    }

    // The server reaps a closed session asynchronously, so the drop can still see one for a moment
    // (ORA-01940).
    private static async Task DropUserAsync(OracleConnection admin, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await AdminAsync(admin, $"DROP USER {Schema} CASCADE", cancellationToken);
                return;
            }
            catch (OracleException exception) when (exception.Number == 1918)
            {
                return;
            }
            catch (OracleException exception) when (exception.Number == 1940 && attempt < 20)
            {
                await Task.Delay(500, cancellationToken);
            }
        }
    }

    private static async Task AdminAsync(OracleConnection admin, string sql, CancellationToken cancellationToken)
    {
        await using var command = admin.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask PrefixMigrateAsync(int throughVersion, CancellationToken cancellationToken)
    {
        var assembly = typeof(OracleMigrator).Assembly;
        var scripts = UpgradeScripts.Ordered(assembly).Take(throughVersion).ToList();
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        foreach (var script in scripts)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = UpgradeScripts.Read(assembly, script)
                .Replace("backwave", Schema, StringComparison.Ordinal);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public ValueTask MigrateToCurrentAsync(CancellationToken cancellationToken)
        => new(OracleMigrator.MigrateAsync(ConnectionString, Schema, cancellationToken: cancellationToken));

    public async ValueTask<int> ReadSchemaVersionAsync(CancellationToken cancellationToken)
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT version FROM {Schema}.schema_version FETCH FIRST 1 ROW ONLY";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async ValueTask ExecuteAsync(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandText = ToSchema(Placeholder().Replace(sql, ":p$1"));
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.Add(Bind($"p{i}", parameters[i]));
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static OracleParameter Bind(string name, object? value) => value switch
    {
        null => new OracleParameter(name, DBNull.Value),
        Guid id => new OracleParameter(name, OracleDbType.Raw) { Size = 16, Value = id.ToByteArray() },
        bool flag => new OracleParameter(name, OracleDbType.Int32) { Value = flag ? 1 : 0 },
        DateTimeOffset instant => new OracleParameter(name, OracleDbType.TimeStampTZ)
        {
            Value = new OracleTimeStampTZ(instant.ToUniversalTime().DateTime, "+00:00"),
        },
        byte[] bytes => new OracleParameter(name, OracleDbType.Blob) { Value = bytes },
        _ => new OracleParameter(name, value),
    };

    [GeneratedRegex(@"@p(\d+)")]
    private static partial Regex Placeholder();

    private static string ToSchema(string sql) => sql.Replace("backwave.", Schema + ".", StringComparison.Ordinal);

    // The consolidated v1 already has every fixture table. This run leaves out the observer delivery and pump rows.
    public int FirstVersionWith(FixtureFeature feature)
        => feature is FixtureFeature.ObserverDeliveries or FixtureFeature.PumpStatus ? int.MaxValue : 1;

    // Oracle reads KEY, VALUE, and CURSOR as plain column names; quoting one would make it case-sensitive.
    public string Quote(string identifier) => identifier;

    public string JobModeColumn => "job_mode";

    // The empty string is NULL on Oracle, so the store writes CHR(1) in its place.
    public string StoredTagText(string text) => text.Length == 0 ? "\u0001" : text;

    public IJobStore CreateStore()
    {
        var bounded = new OracleConnectionStringBuilder(ConnectionString) { MaxPoolSize = 3, MinPoolSize = 0 }.ConnectionString;
        return new OracleJobStore(new OracleStoreOptions { ConnectionString = bounded, SchemaName = Schema });
    }

    public ValueTask ReleaseStoresAsync()
    {
        OracleConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }

    public bool IsTransientFault(Exception exception) => exception switch
    {
        OracleException ora => ora.Number is 60 or 54 or 30006
            or 12170 or 12541 or 12514 or 12518 or 12537 or 12570 or 3113 or 3114 or 28 or 1033 or 12154,
        TimeoutException => true,
        _ => false,
    };

    public async ValueTask<IReadOnlyList<TortureViolation>> RawAuditAsync(CancellationToken cancellationToken)
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var violations = new List<TortureViolation>();
        await RelationalRawAudit.RunAsync(
            violations,
            async sql =>
            {
                await using var command = connection.CreateCommand();
                command.CommandText = ToSchema(sql);
                return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
            });
        return violations;
    }

    public ValueTask DisposeAsync()
    {
        OracleConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }
}
