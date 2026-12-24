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
        foreach (var table in tables)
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
            while (await WaitingOrDoneAsync(migration) is { } wait)
            {
                violations.AddRange(wait.Held.Where(h => tables.Contains(h.Table) && WriteBlockingModes.Contains(h.Mode))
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

    private static async Task<IReadOnlySet<string>> TablesAsync()
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema", connection);
        command.Parameters.AddWithValue("schema", Schema);
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    // Null once the migration is done, or the table lock it waits for in the test schema, with the table locks it holds.
    private static async Task<Wait?> WaitingOrDoneAsync(Task migration)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        while (!migration.IsCompleted)
        {
            await using var command = new SqlCommand(
                """
                SELECT l.request_session_id, l.request_mode, OBJECT_NAME(l.resource_associated_entity_id), l.request_status
                FROM sys.dm_tran_locks l
                WHERE l.resource_database_id = DB_ID() AND l.resource_type = 'OBJECT'
                  AND OBJECT_SCHEMA_NAME(l.resource_associated_entity_id) = @schema
                  AND l.request_session_id IN (
                      SELECT w.request_session_id FROM sys.dm_tran_locks w
                      WHERE w.resource_database_id = DB_ID() AND w.resource_type = 'OBJECT' AND w.request_status <> 'GRANT'
                        AND OBJECT_SCHEMA_NAME(w.resource_associated_entity_id) = @schema)
                """, connection);
            command.Parameters.AddWithValue("schema", Schema);
            var held = new List<(string Table, string Mode)>();
            (string Table, string Mode)? waiting = null;
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    var lockOf = (reader.GetString(2), reader.GetString(1));
                    if (reader.GetString(3) == "GRANT")
                    {
                        held.Add(lockOf);
                    }
                    else
                    {
                        waiting = lockOf;
                    }
                }
            }
            if (waiting is { } w)
            {
                return new Wait(w.Table, w.Mode, held);
            }
            Assert.True(DateTime.UtcNow < deadline, "the migration neither waited nor finished");
            await Task.Delay(10);
        }
        await migration;
        return null;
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
