using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Agents tables under a configured schema name: the migration creates every one of them there, and every
/// Agents operation runs in a database that has no default schema at all, so a query that skipped the schema
/// rewrite fails instead of reaching the default tables.
/// </summary>
[Collection("postgres")]
public sealed class PostgresAgentsSchemaTests
{
    private const string Schema = "bw_agents";
    private const string Database = "backwave_agents_schema";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EveryTableAndFunction_OfTheDefaultSchema_IsCreatedInTheConfiguredSchema()
    {
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await using (var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {Schema} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }
        await PostgresMigrator.MigrateAsync(dataSource);
        await PostgresMigrator.MigrateAsync(dataSource, Schema);

        var expected = await ObjectsAsync(dataSource, "backwave");
        Assert.Contains("table state_blobs", expected);
        Assert.Contains("table agent_run_attributes", expected);
        Assert.Equal(expected, await ObjectsAsync(dataSource, Schema));
    }

    [Fact]
    public async Task AgentsOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var workflowId = Guid.NewGuid();
        var address = new byte[StateBlobAddress.Length];
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition
            {
                WorkflowId = workflowId,
                Members = [new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0)],
            },
            T0, address, "state"u8.ToArray(), [new RunAttribute("tenant", "acme")]));

        Assert.Equal(StateBlobPutResult.AlreadyPresent, await store.PutStateBlobAsync(workflowId, address, "other"u8.ToArray()));
        Assert.Equal("state"u8.ToArray(), (await store.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
        Assert.Equal([workflowId], await store.FindRunsAsync("tenant", "acme", after: null, limit: 10));
    }

    private static async Task<PostgresJobStore> StoreInAnEmptyDatabaseAsync()
    {
        await using (var admin = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString))
        {
            await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {Database} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
            await using var create = admin.CreateCommand($"CREATE DATABASE {Database}");
            await create.ExecuteNonQueryAsync();
        }
        return new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString)
            {
                Database = Database,
                MaxPoolSize = 4,
            }.ConnectionString,
            SchemaName = Schema,
            AutoMigrate = true,
        });
    }

    private static async Task<SortedSet<string>> ObjectsAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT 'table ' || table_name FROM information_schema.tables WHERE table_schema = @schema
            UNION ALL
            SELECT 'function ' || routine_name FROM information_schema.routines WHERE routine_schema = @schema
            UNION ALL
            SELECT 'trigger ' || trigger_name || ' on ' || event_object_table FROM information_schema.triggers
            WHERE trigger_schema = @schema
            """);
        command.Parameters.AddWithValue("schema", schema);
        var objects = new SortedSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0));
        }
        return objects;
    }
}
