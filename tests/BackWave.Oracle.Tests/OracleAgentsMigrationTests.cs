using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The v6 to v7 upgrade in place: a schema the v6 scripts built, with a workflow in it, takes the Agents
/// tables, the audit trigger, and its probe function, keeps its rows, and a later migration changes nothing.
/// The schema is a user of its own, so the test never touches the shared backwave schema.
/// </summary>
[Collection("oracle")]
public sealed class OracleAgentsMigrationTests : IAsyncLifetime
{
    private const string Schema = "bw_v7mig";

    private static readonly string ConnectionString =
        new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
        {
            UserID = Schema,
            Password = Schema,
            Pooling = false,
        }.ConnectionString;

    [Fact]
    public async Task AV6Schema_MigratesInPlaceToV7_AndARerunChangesNothing()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await ApplyScriptsThroughAsync(version: 6);
        Assert.Equal(6, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
        var workflowId = Guid.NewGuid();
        await ExecuteAsync(
            $"INSERT INTO {Schema}.workflows (workflow_id, created_at) VALUES (HEXTORAW('{Hex(workflowId)}'), SYSTIMESTAMP)");

        await OracleMigrator.MigrateAsync(ConnectionString, Schema);

        Assert.Equal(7, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.workflows"));
        Assert.Equal(2, await ScalarAsync(
            """
            SELECT count(*) FROM user_objects
            WHERE object_name IN ('AGENT_AUDIT_EPOCH_FREE', 'AGENT_AUDIT_REGISTER') AND status = 'VALID'
            """));
        Assert.Equal(0, await ScalarAsync($"SELECT epoch FROM {Schema}.agent_control_epoch"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.agent_audit_horizon WHERE epoch = 0 AND horizon_pos = 0"));
        await ExecuteAsync(
            $"""
             INSERT INTO {Schema}.state_blobs (workflow_id, address, content)
             VALUES (HEXTORAW('{Hex(workflowId)}'), HEXTORAW('{new string('A', 64)}'), HEXTORAW('01'))
             """);

        var before = await DdlTimesAsync();
        // last_ddl_time counts whole seconds, so a re-run in the same second could hide a DDL.
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        await OracleMigrator.MigrateAsync(ConnectionString, Schema);

        Assert.Equal(before, await DdlTimesAsync());
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.schema_version"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.agent_control_epoch"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.agent_audit_horizon"));
    }

    // Runs the shipped scripts up to and including the one for the given version, rewritten to the schema the
    // same way the migrator rewrites them.
    private static async Task ApplyScriptsThroughAsync(int version)
    {
        var rewriter = new SchemaRewriter(Schema);
        var assembly = typeof(OracleMigrator).Assembly;
        var scripts = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Take(version);
        foreach (var script in scripts)
        {
            await using var stream = assembly.GetManifestResourceStream(script)!;
            using var reader = new StreamReader(stream);
            await ExecuteAsync(rewriter.Rewrite(await reader.ReadToEndAsync()));
        }
    }

    // Every object of the schema with the instant of its last DDL, so a re-run that recreated or altered one
    // shows.
    private static async Task<SortedSet<string>> DdlTimesAsync()
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT object_type || ' ' || object_name || ' ' || TO_CHAR(last_ddl_time, 'YYYY-MM-DD HH24:MI:SS') FROM user_objects";
        var objects = new SortedSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0));
        }
        return objects;
    }

    private static string Hex(Guid id) => Convert.ToHexString(id.ToByteArray());

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => OracleTestDatabase.DropUserAsync(Schema);
}
