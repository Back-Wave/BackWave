using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The schema version only goes up. A node of an older release can migrate a database that a newer release
/// already stamped, with coordination on or off, and the version stays where the newer release left it. A
/// migration after an older node set the version back reaches the current version, and never writes a lower
/// one on the way.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerMigrationVersionTests
{
    private const string Schema = "bw_version";

    public static TheoryData<int> Scripts => [.. Enumerable.Range(1, SqlServerMigrator.ExpectedSchemaVersion)];

    public static TheoryData<int, bool> SetBackVersions()
    {
        var data = new TheoryData<int, bool>();
        foreach (var version in Enumerable.Range(1, SqlServerMigrator.ExpectedSchemaVersion - 1))
        {
            data.Add(version, true);
            data.Add(version, false);
        }
        return data;
    }

    // A node that read the version, then ran the next script after a newer node had already stamped past it.
    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task AScriptThatRunsAfterANewerNodeStampedPastIt_LeavesTheVersion(int script)
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        await SqlServerTestDatabase.DropSchemaAsync(Schema);
        for (var earlier = 1; earlier < script; earlier++)
        {
            await RunScriptAsync(earlier);
        }
        if (script > 1)
        {
            await StampAsync(SqlServerMigrator.ExpectedSchemaVersion + 1);
        }

        await RunScriptAsync(script);

        Assert.Equal(script > 1 ? SqlServerMigrator.ExpectedSchemaVersion + 1 : 1, await VersionAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationOnANewerSchema_NeverWritesALowerVersion(bool coordinate)
    {
        await CurrentSchemaAsync();
        await StampAsync(SqlServerMigrator.ExpectedSchemaVersion + 1);
        await RefuseALowerStampAsync();

        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema, coordinate);

        Assert.Equal(SqlServerMigrator.ExpectedSchemaVersion + 1, await VersionAsync());
    }

    [Theory]
    [MemberData(nameof(SetBackVersions))]
    public async Task AMigrationAfterAnOlderNodeSetTheVersionBack_RaisesItToTheCurrentVersion(int setBackTo, bool coordinate)
    {
        await CurrentSchemaAsync();
        await StampAsync(setBackTo);
        await RefuseALowerStampAsync();

        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema, coordinate);

        Assert.Equal(SqlServerMigrator.ExpectedSchemaVersion, await VersionAsync());
    }

    private static async Task CurrentSchemaAsync()
    {
        // Turns on read-committed snapshot isolation in the shared database first, as every store test does.
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        await SqlServerTestDatabase.DropSchemaAsync(Schema);
        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);
    }

    private static async Task RunScriptAsync(int script)
    {
        var assembly = typeof(SqlServerMigrator).Assembly;
        var name = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ElementAt(script - 1);
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        await ExecuteAsync(new SchemaRewriter(Schema).Rewrite(await reader.ReadToEndAsync()));
    }

    // A trigger that fails any write of a lower version, so a stamp that goes down at any point of a run fails it.
    private static Task RefuseALowerStampAsync() => ExecuteAsync(
        $"""
        CREATE TRIGGER {Schema}.refuse_lower_stamp ON {Schema}.schema_version AFTER UPDATE AS
        IF EXISTS (SELECT 1 FROM inserted i CROSS JOIN deleted d WHERE i.version < d.version)
            THROW 50440, 'schema version set back', 1;
        """);

    private static Task StampAsync(int version) => ExecuteAsync($"UPDATE {Schema}.schema_version SET version = {version}");

    private static async Task<int> VersionAsync()
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT version FROM {Schema}.schema_version", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
