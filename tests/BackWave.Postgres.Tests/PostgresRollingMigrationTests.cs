using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The migration runs during a rolling deploy, while nodes of an earlier version still read and write the
/// tables of their version. It must never deadlock with them: a deadlock rolls the whole migration back, or
/// fails the node's operation.
/// </summary>
[Collection("postgres")]
public sealed class PostgresRollingMigrationTests
{
    private const string Schema = "bw_rolling";

    // The lock modes that a node's write, a RowExclusiveLock, waits for.
    private static readonly string[] WriteBlockingModes = ["ShareLock", "ShareRowExclusiveLock", "ExclusiveLock", "AccessExclusiveLock"];

    // 5 is the schema of 1.9.0 and 1.10, the oldest release a rolling deploy to this one starts from.
    public static TheoryData<int> EarlierVersions => [.. Enumerable.Range(5, PostgresMigrator.ExpectedSchemaVersion - 5)];

    [Theory]
    [MemberData(nameof(EarlierVersions))]
    public async Task ANodeTransactionThatReadsEveryTableAndThenWritesThem_CommitsAlongsideTheMigration(int from)
    {
        await using var dataSource = await SchemaAtAsync(from);
        var tables = string.Join(", ", (await RelationsAsync(dataSource, "r")).Select(t => $"{Schema}.{t}"));
        await using var node = await dataSource.OpenConnectionAsync();
        await using var transaction = await node.BeginTransactionAsync();
        await ExecuteAsync(node, $"LOCK TABLE {tables} IN ACCESS SHARE MODE");

        var migration = PostgresMigrator.MigrateAsync(dataSource, Schema);
        await WaitingOrDoneAsync(dataSource, migration);
        await ExecuteAsync(node, $"LOCK TABLE {tables} IN ROW EXCLUSIVE MODE");
        await transaction.CommitAsync();
        await migration.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await VersionAsync(dataSource));
    }

    // Each wait of the migration is a chance to deadlock with a node that holds the lock the migration waits for.
    // A node's transaction can wait for any lock the migration holds that conflicts with a write, so while the
    // migration waits, it must hold none on a relation that a node of the earlier version uses. Every relation is
    // held by a node transaction that writes it, and then by one that only reads it, and each is let go only after
    // the migration has waited on it, so the test sees every wait the migration makes.
    [Theory]
    [MemberData(nameof(EarlierVersions))]
    public async Task WhileTheMigrationWaitsForALock_ItHoldsNoLockThatANodeWriteWaitsFor(int from)
    {
        await using var dataSource = await SchemaAtAsync(from);
        var relations = await RelationsAsync(dataSource, "r");
        var existing = (await RelationsAsync(dataSource, "r", "i", "S")).ToHashSet();
        var holders = new Dictionary<string, Stack<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)>>();
        foreach (var table in relations)
        {
            holders[table] = new();
            foreach (var mode in new[] { "ACCESS SHARE", "ROW EXCLUSIVE" })
            {
                var connection = await dataSource.OpenConnectionAsync();
                var transaction = await connection.BeginTransactionAsync();
                await ExecuteAsync(connection, $"LOCK TABLE {Schema}.{table} IN {mode} MODE");
                holders[table].Push((connection, transaction));
            }
        }

        var violations = new List<string>();
        var migration = PostgresMigrator.MigrateAsync(dataSource, Schema);
        try
        {
            while (await WaitingOrDoneAsync(dataSource, migration) is { } wait)
            {
                violations.AddRange(wait.Held.Where(h => existing.Contains(h.Relation) && WriteBlockingModes.Contains(h.Mode))
                    .Select(h => $"waits for {wait.Mode} on {wait.Relation} while it holds {h.Mode} on {h.Relation}"));
                var (connection, transaction) = holders[wait.Relation].Pop();
                await transaction.CommitAsync();
                await connection.DisposeAsync();
            }
            await migration.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            foreach (var (connection, _) in holders.Values.SelectMany(h => h))
            {
                await connection.DisposeAsync();
            }
        }

        Assert.Empty(violations.Distinct());
        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await VersionAsync(dataSource));
    }

    // A fresh schema stamped at the given version, made by the embedded scripts up to it, as the release that
    // shipped that version left it.
    private static async Task<NpgsqlDataSource> SchemaAtAsync(int version)
    {
        var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        var rewriter = new SchemaRewriter(Schema);
        var assembly = typeof(PostgresMigrator).Assembly;
        foreach (var script in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal).Take(version))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(script)!);
            await ExecuteAsync(connection, rewriter.Rewrite(await reader.ReadToEndAsync()));
        }
        Assert.Equal(version, await VersionAsync(dataSource));
        return dataSource;
    }

    private static async Task<IReadOnlyList<string>> RelationsAsync(NpgsqlDataSource dataSource, params string[] kinds)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = @schema AND c.relkind::text = ANY(@kinds) ORDER BY c.relname");
        command.Parameters.AddWithValue("schema", Schema);
        command.Parameters.AddWithValue("kinds", kinds);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    // Null once the migration is done, or the lock it waits for in the test schema, with the relation locks it holds.
    private static async Task<Wait?> WaitingOrDoneAsync(NpgsqlDataSource dataSource, Task migration)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!migration.IsCompleted)
        {
            await using var command = dataSource.CreateCommand(
                """
                SELECT w.pid, c.relname, w.mode
                FROM pg_locks w
                JOIN pg_class c ON c.oid = w.relation
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE NOT w.granted AND n.nspname = @schema
                """);
            command.Parameters.AddWithValue("schema", Schema);
            await using (var reader = await command.ExecuteReaderAsync())
            {
                if (await reader.ReadAsync())
                {
                    var (pid, relation, mode) = (reader.GetInt32(0), reader.GetString(1), reader.GetString(2));
                    await reader.DisposeAsync();
                    return new Wait(relation, mode, await HeldAsync(dataSource, pid));
                }
            }
            Assert.True(DateTime.UtcNow < deadline, "the migration neither waited nor finished");
            await Task.Delay(10);
        }
        await migration;
        return null;
    }

    private static async Task<IReadOnlyList<(string Relation, string Mode)>> HeldAsync(NpgsqlDataSource dataSource, int pid)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT c.relname, l.mode
            FROM pg_locks l
            JOIN pg_class c ON c.oid = l.relation
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE l.pid = @pid AND l.granted AND n.nspname = @schema
            """);
        command.Parameters.AddWithValue("pid", pid);
        command.Parameters.AddWithValue("schema", Schema);
        var held = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            held.Add((reader.GetString(0), reader.GetString(1)));
        }
        return held;
    }

    private static async Task<int> VersionAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand($"SELECT version FROM {Schema}.schema_version");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Wait(string Relation, string Mode, IReadOnlyList<(string Relation, string Mode)> Held);
}
