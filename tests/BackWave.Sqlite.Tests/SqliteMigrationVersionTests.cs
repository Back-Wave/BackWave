using System.Globalization;
using BackWave.Sqlite;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

/// <summary>
/// The schema version only goes up. A process that migrates a file a newer release already stamped, with
/// coordination on or off, leaves the version where the newer release left it, and never writes a lower one
/// on the way.
/// </summary>
public sealed class SqliteMigrationVersionTests
{
    public static TheoryData<int> Scripts => [.. Enumerable.Range(1, SqliteMigrator.ExpectedSchemaVersion)];

    // A process that read the version, then ran the next script after a newer process had already stamped
    // past it.
    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task AScriptThatRunsAfterANewerNodeStampedPastIt_LeavesTheVersion(int script)
    {
        await using var file = new TempFile();
        await using var connection = await file.OpenAsync();
        for (var earlier = 1; earlier < script; earlier++)
        {
            await ExecuteAsync(connection, ScriptSql(earlier));
        }
        if (script > 1)
        {
            await ExecuteAsync(connection, $"UPDATE backwave_schema_version SET version = {SqliteMigrator.ExpectedSchemaVersion + 1}");
        }

        await ExecuteAsync(connection, ScriptSql(script));

        Assert.Equal(script > 1 ? SqliteMigrator.ExpectedSchemaVersion + 1 : 1, await VersionAsync(connection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationOnANewerFile_NeverWritesALowerVersion(bool coordinate)
    {
        await using var file = new TempFile();
        await SqliteMigrator.MigrateAsync(file.ConnectionString);
        await using (var connection = await file.OpenAsync())
        {
            await ExecuteAsync(connection, $"UPDATE backwave_schema_version SET version = {SqliteMigrator.ExpectedSchemaVersion + 1}");
            await RefuseALowerStampAsync(connection);
        }

        await SqliteMigrator.MigrateAsync(file.ConnectionString, "backwave", coordinate);

        await using var check = await file.OpenAsync();
        Assert.Equal(SqliteMigrator.ExpectedSchemaVersion + 1, await VersionAsync(check));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationAfterAnOlderProcessSetTheVersionBack_RaisesItToTheCurrentVersion(bool coordinate)
    {
        for (var setBackTo = 1; setBackTo < SqliteMigrator.ExpectedSchemaVersion; setBackTo++)
        {
            await using var file = new TempFile();
            await SqliteMigrator.MigrateAsync(file.ConnectionString);
            await using (var connection = await file.OpenAsync())
            {
                await ExecuteAsync(connection, $"UPDATE backwave_schema_version SET version = {setBackTo}");
                await RefuseALowerStampAsync(connection);
            }

            await SqliteMigrator.MigrateAsync(file.ConnectionString, "backwave", coordinate);

            await using var check = await file.OpenAsync();
            Assert.Equal(SqliteMigrator.ExpectedSchemaVersion, await VersionAsync(check));
        }
    }

    // A trigger that fails any write of a lower version, so a stamp that goes down at any point of a run fails it.
    private static Task RefuseALowerStampAsync(SqliteConnection connection) => ExecuteAsync(connection,
        """
        CREATE TRIGGER refuse_lower_stamp BEFORE UPDATE ON backwave_schema_version
        WHEN NEW.version < OLD.version
        BEGIN
            SELECT RAISE(ABORT, 'schema version set back');
        END;
        """);

    private static string ScriptSql(int script)
    {
        var assembly = typeof(SqliteMigrator).Assembly;
        var name = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ElementAt(script - 1);
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private static async Task<long> VersionAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM backwave_schema_version";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TempFile : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"backwave_sqlite_{Guid.NewGuid():N}.db");

        public string ConnectionString => $"Data Source={_path};Pooling=False";

        public async Task<SqliteConnection> OpenAsync()
        {
            var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync();
            return connection;
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(_path + suffix); } catch (IOException) { }
            }
            return ValueTask.CompletedTask;
        }
    }
}
