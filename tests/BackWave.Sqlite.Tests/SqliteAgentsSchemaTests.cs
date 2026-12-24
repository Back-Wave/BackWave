using System.Text.RegularExpressions;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed partial class SqliteAgentsSchemaTests
{
    private const string Prefix = "myapp";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UnderACustomPrefix_EveryAgentsTableAndIndex_ExistsWithThePrefix_AndNoneWithTheDefault()
    {
        var created = CreatedObjects(AgentsScript());
        Assert.NotEmpty(created);
        Assert.Equal(AnyCreate().Matches(AgentsScript()).Count, created.Count);
        Assert.All(created, o => Assert.Contains("backwave_", o.Name, StringComparison.Ordinal));

        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}", Prefix);
        await using var connection = await OpenAsync(temp.Path);
        var present = (await SchemaAsync(connection)).Select(o => (o.Type, o.Name)).ToHashSet();

        Assert.All(created, o => Assert.Contains((o.Type, Prefixed(o.Name)), present));
        Assert.All(created, o => Assert.DoesNotContain(o, present));
    }

    [Fact]
    public async Task TheAgentsScript_RunsAgainCleanly_OnAV7File()
    {
        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        var (runId, address) = await StartRunAsync(temp.Store);
        await using var connection = await OpenAsync(temp.Path);
        await ExecuteAsync(connection, $"UPDATE {Prefix}_agent_control_epoch SET epoch = 41");
        var before = await SchemaAsync(connection);

        await ExecuteAsync(connection, Prefixed(AgentsScript()));

        Assert.Equal(before, await SchemaAsync(connection));
        await AssertRunAndEpochKeptAsync(temp.Store, connection, runId, address);
    }

    [Fact]
    public async Task TheMigrator_RerunsTheAgentsScriptCleanly_OnAFileStampedBackTo6()
    {
        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        var (runId, address) = await StartRunAsync(temp.Store);
        await using var connection = await OpenAsync(temp.Path);
        await ExecuteAsync(connection, $"UPDATE {Prefix}_agent_control_epoch SET epoch = 41");
        await ExecuteAsync(connection, $"UPDATE {Prefix}_schema_version SET version = 6");
        var before = await SchemaAsync(connection);

        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}", Prefix);

        await SqliteMigrator.VerifySchemaVersionAsync($"Data Source={temp.Path}", Prefix);
        Assert.Equal(before, await SchemaAsync(connection));
        await AssertRunAndEpochKeptAsync(temp.Store, connection, runId, address);
    }

    [Fact]
    public async Task TheAgentsScript_RerunOnANewerFile_KeepsItsVersion()
    {
        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}", Prefix);
        await using var connection = await OpenAsync(temp.Path);
        await ExecuteAsync(connection, $"UPDATE {Prefix}_schema_version SET version = 8");

        await ExecuteAsync(connection, Prefixed(AgentsScript()));

        Assert.Equal(8, await ScalarAsync(connection, $"SELECT version FROM {Prefix}_schema_version"));
    }

    [Fact]
    public async Task TheSweep_PurgesTheRunBudgetsOfASegmentThatAnOlderNodePrunedWithoutThem()
    {
        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        var (runId, _) = await StartRunAsync(temp.Store);
        await using var connection = await OpenAsync(temp.Path);
        await ExecuteAsync(connection, $"DELETE FROM {Prefix}_jobs WHERE workflow_id = '{runId}'");
        await ExecuteAsync(connection, $"DELETE FROM {Prefix}_workflows WHERE workflow_id = '{runId}'");
        Assert.Equal(1, await ScalarAsync(connection, $"SELECT COUNT(*) FROM {Prefix}_agent_budgets"));

        await temp.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, maxJobs: 32);

        Assert.Equal(0, await ScalarAsync(connection, $"SELECT COUNT(*) FROM {Prefix}_agent_budgets"));
    }

    [Fact]
    public async Task StateBlobAndRunIndexOps_RunUnderTheCustomPrefix()
    {
        await using var temp = TempSqliteStore.Create(tablePrefix: Prefix);
        var (runId, address) = await StartRunAsync(temp.Store);
        var later = Enumerable.Repeat((byte)7, StateBlobAddress.Length).ToArray();

        Assert.Equal(StateBlobPutResult.Stored, await temp.Store.PutStateBlobAsync(runId, later, "later"u8.ToArray()));
        Assert.Equal(StateBlobPutResult.AlreadyPresent, await temp.Store.PutStateBlobAsync(runId, later, "other"u8.ToArray()));
        Assert.Equal("later"u8.ToArray(), (await temp.Store.GetStateBlobAsync(runId, later))!.Value.ToArray());
        Assert.Equal("state"u8.ToArray(), (await temp.Store.GetStateBlobAsync(runId, address))!.Value.ToArray());
        Assert.Equal([runId], await temp.Store.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal([("tenant", "acme")], (await temp.Store.GetRunAttributesAsync(runId)).Select(r => (r.Key, r.Value)));

        await using var connection = await OpenAsync(temp.Path);
        Assert.Equal(2L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_state_blobs"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_run_attributes"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_budgets WHERE consumed = 0"));
    }

    private static async Task<(Guid RunId, byte[] Address)> StartRunAsync(SqliteJobStore store)
    {
        var (runId, address) = (Guid.NewGuid(), new byte[StateBlobAddress.Length]);
        var workflow = new WorkflowDefinition
        {
            WorkflowId = runId,
            Members = [new NewJob(Guid.NewGuid(), "root", "{}"u8.ToArray(), "default", T0)],
        };
        NewBudget budget = new() { BudgetKey = $"run:{runId:N}/tokens", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 50, WorkflowId = runId };
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.StartRunAsync(workflow, T0, address, "state"u8.ToArray(), [new("tenant", "acme")], [budget]));
        return (runId, address);
    }

    private static async Task AssertRunAndEpochKeptAsync(SqliteJobStore store, SqliteConnection connection, Guid runId, byte[] address)
    {
        Assert.Equal((long)SqliteMigrator.ExpectedSchemaVersion, await ScalarAsync(connection, $"SELECT version FROM {Prefix}_schema_version"));
        Assert.Equal(41L, await ScalarAsync(connection, $"SELECT epoch FROM {Prefix}_agent_control_epoch"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_control_epoch"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM {Prefix}_agent_budgets"));
        Assert.Equal([runId], await store.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal("state"u8.ToArray(), (await store.GetStateBlobAsync(runId, address))!.Value.ToArray());
    }

    private static string AgentsScript()
    {
        var assembly = typeof(SqliteMigrator).Assembly;
        using var stream = assembly.GetManifestResourceStream(
            assembly.GetManifestResourceNames().Single(name => name.EndsWith("0007_agents.sql", StringComparison.Ordinal)))!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static List<(string Type, string Name)> CreatedObjects(string script)
        => [.. CreatedObject().Matches(script).Select(match => (match.Groups["type"].Value.ToLowerInvariant(), match.Groups["name"].Value))];

    private static string Prefixed(string sql) => new SchemaRewriter(Prefix).Rewrite(sql);

    [GeneratedRegex(
        @"^CREATE[ \t]+(?:UNIQUE[ \t]+)?(?<type>TABLE|INDEX)[ \t]+IF[ \t]+NOT[ \t]+EXISTS[ \t]+(?<name>\w+)",
        RegexOptions.Multiline)]
    private static partial Regex CreatedObject();

    [GeneratedRegex(@"^[ \t]*CREATE\b", RegexOptions.Multiline)]
    private static partial Regex AnyCreate();

    private static async Task<List<(string Type, string Name, string? Sql)>> SchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_master ORDER BY type, name";
        var objects = new List<(string, string, string?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return objects;
    }

    private static async Task<SqliteConnection> OpenAsync(string path)
    {
        var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
