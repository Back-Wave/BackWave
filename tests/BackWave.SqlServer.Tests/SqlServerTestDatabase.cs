using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The dockerized test database (docker compose up -d sqlserver). Creates the database and
/// migrates once per run, then deletes between tests so every test sees a fresh store.
/// </summary>
public static class SqlServerTestDatabase
{
    private const string Database = "backwave_test";

    private static readonly string MasterConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_SQLSERVER_MASTER_DSN")
        ?? "Server=localhost,14330;User Id=sa;Password=BackWave!Passw0rd;TrustServerCertificate=true;Database=master";

    public static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_SQLSERVER_DSN")
        ?? $"Server=localhost,14330;User Id=sa;Password=BackWave!Passw0rd;TrustServerCertificate=true;Database={Database}";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _migrated;

    public static async ValueTask<SqlServerJobStore> CreateFreshStoreAsync(
        JobHistoryPolicy historyPolicy = JobHistoryPolicy.TransitionsAndFailureDetail)
    {
        await Gate.WaitAsync();
        try
        {
            if (!_migrated)
            {
                try
                {
                    await using var master = new SqlConnection(MasterConnectionString);
                    await master.OpenAsync();
                    await using var create = new SqlCommand(
                        $"IF DB_ID('{Database}') IS NULL CREATE DATABASE [{Database}]", master);
                    await create.ExecuteNonQueryAsync();
                }
                catch (SqlException exception)
                {
                    throw new InvalidOperationException(
                        "SQL Server is not reachable. Start it with: docker compose up -d sqlserver", exception);
                }
                await SqlServerMigrator.MigrateAsync(ConnectionString);
                _migrated = true;
            }

            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var wipe = new SqlCommand(Wipe("backwave"), connection);
            await wipe.ExecuteNonQueryAsync();
        }
        finally
        {
            Gate.Release();
        }

        return new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = ConnectionString,
            HistoryPolicy = historyPolicy,
        });
    }

    // Deletes every row of a migrated schema and puts its one-row tables back to their seed. FK order: child
    // rows first. DELETE, not TRUNCATE: job_parents, job_tags and the Agents tables reference other tables.
    public static string Wipe(string schema) =>
        $"""
         DELETE FROM {schema}.state_blobs; DELETE FROM {schema}.agent_run_attributes;
         DELETE FROM {schema}.agent_run_continuations; DELETE FROM {schema}.agent_signals;
         DELETE FROM {schema}.agent_holds; DELETE FROM {schema}.agent_timeouts; DELETE FROM {schema}.agent_inboxes;
         DELETE FROM {schema}.agent_taken_keys; DELETE FROM {schema}.agent_controls; DELETE FROM {schema}.agent_audit;
         DELETE FROM {schema}.agent_audit_run_attributes; DELETE FROM {schema}.agent_audit_approvals;
         DELETE FROM {schema}.agent_audit_holds; DELETE FROM {schema}.agent_audit_exporters;
         DELETE FROM {schema}.agent_budget_reservation_lines; DELETE FROM {schema}.agent_budget_reservations;
         DELETE FROM {schema}.agent_budgets;
         UPDATE {schema}.agent_control_epoch SET epoch = 0;
         UPDATE {schema}.agent_audit_horizon SET epoch = 0, candidate_pos = NULL, horizon_pos = 0;
         DELETE FROM {schema}.workflow_edges; DELETE FROM {schema}.job_parents; DELETE FROM {schema}.job_tags;
         DELETE FROM {schema}.jobs; DELETE FROM {schema}.workflows; DELETE FROM {schema}.schedules;
         DELETE FROM {schema}.queue_limits; DELETE FROM {schema}.operator_audit; DELETE FROM {schema}.observers;
         DELETE FROM {schema}.observer_deliveries; DELETE FROM {schema}.observer_dead_letters;
         DELETE FROM {schema}.pumps;
         """;

    /// <summary>Opens a connection as the store's user, for a test that holds a transaction or a lock of its own.</summary>
    public static async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// Deletes a workflow's jobs and then its workflows row and touches no Agents table, as a node on the previous
    /// schema version would. Unlike that node's sweep, it ignores the job states and does not skip a locked row.
    /// </summary>
    public static async Task OlderNodePurgeAsync(Guid workflowId)
    {
        await using var connection = await OpenAsync();
        await using var purge = new SqlCommand(
            "DELETE FROM backwave.jobs WHERE workflow_id = @id; DELETE FROM backwave.workflows WHERE workflow_id = @id;",
            connection);
        purge.Parameters.AddWithValue("id", workflowId);
        await purge.ExecuteNonQueryAsync();
    }

    /// <summary>How many inbox rows the run has: 1 from its first signal inbox call until the sweep deletes it.</summary>
    public static async Task<int> InboxRowsAsync(Guid runId)
    {
        await using var connection = await OpenAsync();
        await using var count = new SqlCommand("SELECT COUNT(*) FROM backwave.agent_inboxes WHERE run_id = @runId", connection);
        count.Parameters.AddWithValue("runId", runId);
        return (int)(await count.ExecuteScalarAsync())!;
    }

    // SQL Server won't DROP a schema that still owns objects, so drop the schema's tables (FKs first)
    // and sequences, then the schema itself. Guarded on SCHEMA_ID so a first run against a never-created
    // schema is a no-op.
    public static async Task DropSchemaAsync(string schema)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var drop = new SqlCommand(
            $"""
            IF SCHEMA_ID('{schema}') IS NOT NULL
            BEGIN
                DECLARE @sql nvarchar(max) = N'';
                SELECT @sql += 'ALTER TABLE ' + QUOTENAME(s.name) + '.' + QUOTENAME(t.name)
                             + ' DROP CONSTRAINT ' + QUOTENAME(f.name) + ';'
                  FROM sys.foreign_keys f
                  JOIN sys.tables t ON f.parent_object_id = t.object_id
                  JOIN sys.schemas s ON t.schema_id = s.schema_id
                  WHERE s.name = '{schema}';
                SELECT @sql += 'DROP TABLE ' + QUOTENAME(s.name) + '.' + QUOTENAME(t.name) + ';'
                  FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id
                  WHERE s.name = '{schema}';
                SELECT @sql += 'DROP SEQUENCE ' + QUOTENAME(s.name) + '.' + QUOTENAME(sq.name) + ';'
                  FROM sys.sequences sq JOIN sys.schemas s ON sq.schema_id = s.schema_id
                  WHERE s.name = '{schema}';
                IF LEN(@sql) > 0 EXEC sp_executesql @sql;
                EXEC('DROP SCHEMA {schema}');
            END
            """,
            connection);
        await drop.ExecuteNonQueryAsync();
    }
}


/// <summary>Serializes every SQL Server test class — they share one database.</summary>
[CollectionDefinition("sqlserver")]
public sealed class SqlServerCollection;
