using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The migration runs during a rolling deploy, while nodes of an earlier version still read and write the
/// tables of their version. It must never deadlock with them: a deadlock rolls the whole migration back, or
/// fails the node's operation.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerRollingMigrationTests
{
    private const string Schema = "bw_rolling";

    // The table lock modes that a node's write, an IX lock on the table, waits for.
    private static readonly string[] WriteBlockingModes = ["S", "U", "SIU", "SIX", "UIX", "X", "Sch-M"];

    // The oldest release a rolling deploy to this one starts from.
    private const int SchemaOf1_9 = 6;

    public static TheoryData<int> EarlierVersions =>
        [.. Enumerable.Range(SchemaOf1_9, SqlServerMigrator.ExpectedSchemaVersion - SchemaOf1_9)];

    // A deadlock needs the migration to wait while it holds a lock that a node's write waits for. Each table is
    // held with an exclusive table lock, let go only once the migration waits on it, so the test sees the first
    // wait the migration makes on each table.
    [Theory]
    [MemberData(nameof(EarlierVersions))]
    public async Task WhileTheMigrationWaitsForALock_ItHoldsNoLockThatANodeWriteWaitsFor(int from)
    {
        // Turns on read-committed snapshot isolation, whose ALTER DATABASE would end the holders' connections.
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        await SchemaAtAsync(from);
        var tables = await TablesAsync();
        var holders = new Dictionary<string, (SqlConnection Connection, SqlTransaction Transaction)>();
        foreach (var table in tables.Values)
        {
            var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
            await connection.OpenAsync();
            var transaction = connection.BeginTransaction();
            await using (var command = new SqlCommand($"SELECT COUNT(*) FROM {Schema}.{table} WITH (TABLOCKX, HOLDLOCK)", connection, transaction))
            {
                await command.ExecuteScalarAsync();
            }
            holders[table] = (connection, transaction);
        }

        var violations = new List<string>();
        var migration = SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);
        try
        {
            while (await WaitingOrDoneAsync(migration, tables) is { } wait)
            {
                violations.AddRange(wait.Held.Where(h => WriteBlockingModes.Contains(h.Mode))
                    .Select(h => $"waits for {wait.Mode} on {wait.Table} while it holds {h.Mode} on {h.Table}"));
                // A wait that outlives its holder is the one this loop just let go, not yet granted.
                if (holders.Remove(wait.Table, out var holder))
                {
                    await holder.Transaction.CommitAsync();
                    await holder.Connection.DisposeAsync();
                }
                else
                {
                    await Task.Delay(10);
                }
            }
            await migration.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            foreach (var (connection, _) in holders.Values)
            {
                await connection.DisposeAsync();
            }
        }

        Assert.Empty(violations.Distinct());
        Assert.Equal(SqlServerMigrator.ExpectedSchemaVersion, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
    }

    private static async Task SchemaAtAsync(int version)
    {
        await SqlServerTestDatabase.DropSchemaAsync(Schema);
        var assembly = typeof(SqlServerMigrator).Assembly;
        foreach (var script in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal).Take(version))
        {
            await using var stream = assembly.GetManifestResourceStream(script)!;
            using var reader = new StreamReader(stream);
            await ExecuteAsync(new SchemaRewriter(Schema).Rewrite(await reader.ReadToEndAsync()));
        }
        Assert.Equal(version, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
    }

    // The tables by object id. The lock poll below never reads the catalog: a catalog read can wait on the
    // objects the migration creates and has not committed.
    private static async Task<IReadOnlyDictionary<long, string>> TablesAsync()
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT t.object_id, t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema",
            connection);
        command.Parameters.AddWithValue("schema", Schema);
        var tables = new Dictionary<long, string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables[reader.GetInt32(0)] = reader.GetString(1);
        }
        return tables;
    }

    // Null once the migration is done, or the lock it waits for on one of the tables, with the locks it holds on them.
    private static async Task<Wait?> WaitingOrDoneAsync(Task migration, IReadOnlyDictionary<long, string> tables)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        while (!migration.IsCompleted)
        {
            await using var command = new SqlCommand(
                """
                SELECT request_session_id, resource_associated_entity_id, request_mode, request_status
                FROM sys.dm_tran_locks
                WHERE resource_database_id = DB_ID() AND resource_type = 'OBJECT'
                """, connection);
            var locks = new List<(int Session, string Table, string Mode, bool Granted)>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    if (tables.TryGetValue(reader.GetInt64(1), out var table))
                    {
                        locks.Add((reader.GetInt32(0), table, reader.GetString(2), reader.GetString(3) == "GRANT"));
                    }
                }
            }
            if (locks.FirstOrDefault(l => !l.Granted) is { Table: not null } waiting)
            {
                return new Wait(
                    waiting.Table, waiting.Mode,
                    [.. locks.Where(l => l.Session == waiting.Session && l.Granted).Select(l => (l.Table, l.Mode))]);
            }
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"the migration neither waited on a table nor finished. Waits: {await WaitsAsync(connection)}");
            }
            await Task.Delay(10);
        }
        await migration;
        return null;
    }

    private static async Task<string> WaitsAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            """
            SELECT CONCAT(t.session_id, ' ', t.wait_type, ' ', t.wait_duration_ms, 'ms on ', t.resource_description,
                          ' blocked by ', t.blocking_session_id)
            FROM sys.dm_os_waiting_tasks t JOIN sys.dm_exec_sessions s ON s.session_id = t.session_id
            WHERE s.is_user_process = 1
            """, connection);
        var waits = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            waits.Add(reader.GetString(0));
        }
        return string.Join("; ", waits);
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private sealed record Wait(string Table, string Mode, IReadOnlyList<(string Table, string Mode)> Held);
}
