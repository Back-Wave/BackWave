using BackWave.Postgres;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The dockerized test database (docker compose up -d postgres). Migrates once per run and
/// truncates between tests so every test sees a fresh store.
/// </summary>
public static class PostgresTestDatabase
{
    // Tests construct stores and never dispose them, so every pool closes its idle connections after a second.
    // Otherwise each lingers for Npgsql's default five minutes, and a long suite trips max_connections (53300).
    public static readonly string ConnectionString = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("BACKWAVE_POSTGRES_DSN")
        ?? "Host=localhost;Port=5499;Username=backwave;Password=backwave;Database=backwave_test")
    {
        ConnectionIdleLifetime = 1,
        ConnectionPruningInterval = 1,
    }.ConnectionString;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _migrated;

    public static async ValueTask<PostgresJobStore> CreateFreshStoreAsync(
        JobHistoryPolicy historyPolicy = JobHistoryPolicy.TransitionsAndFailureDetail, StoreBounds? bounds = null,
        string? applicationName = null)
    {
        await Gate.WaitAsync();
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
            if (!_migrated)
            {
                try
                {
                    await PostgresMigrator.MigrateAsync(dataSource);
                }
                catch (NpgsqlException exception)
                {
                    throw new InvalidOperationException(
                        "Postgres is not reachable. Start it with: docker compose up -d postgres", exception);
                }
                _migrated = true;
            }

            await using var truncate = dataSource.CreateCommand(
                "TRUNCATE backwave.jobs, backwave.job_parents, backwave.job_tags, backwave.schedules, backwave.queue_limits, " +
                "backwave.operator_audit, backwave.observers, backwave.observer_deliveries, " +
                "backwave.observer_dead_letters, backwave.workflows, backwave.workflow_edges, backwave.pumps, backwave.agent_inboxes, " +
                "backwave.agent_controls, backwave.agent_audit, backwave.agent_audit_run_attributes, backwave.agent_audit_approvals, " +
                "backwave.agent_audit_holds, backwave.agent_audit_exporters, backwave.agent_budgets, backwave.agent_budget_reservations, " +
                "backwave.agent_budget_reservation_lines, backwave.agent_taken_keys, backwave.agent_runs, backwave.purge_walks RESTART IDENTITY CASCADE; " +
                "UPDATE backwave.agent_control_epoch SET epoch = 0; " +
                "UPDATE backwave.agent_audit_horizon SET epoch = 0, candidate_pos = NULL, horizon_pos = 0");
            await truncate.ExecuteNonQueryAsync();
        }
        finally
        {
            Gate.Release();
        }

        var bounded = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            MaxPoolSize = 4,
            ApplicationName = applicationName,
        }.ConnectionString;

        return new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = bounded,
            HistoryPolicy = historyPolicy,
            Bounds = bounds ?? StoreBounds.Default,
        });
    }

    public static NpgsqlTransaction BeginRepeatableReadPastItsFirstSnapshot(NpgsqlConnection connection)
    {
        var transaction = connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        using (var read = new NpgsqlCommand("SELECT 1", connection, transaction))
        {
            read.ExecuteScalar();
        }
        return transaction;
    }

    /// <summary>
    /// Waits until a backend whose application name is <paramref name="applicationName"/> waits on a
    /// lock (on <paramref name="waitEvent"/>, when given). Fails the test after five seconds.
    /// </summary>
    public static async Task WaitForLockWaitAsync(string applicationName, string? waitEvent = null)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var waiting = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND application_name = @app AND wait_event_type = 'Lock'
              AND (@event::text IS NULL OR wait_event = @event)
            """, connection);
        waiting.Parameters.AddWithValue("app", applicationName);
        waiting.Parameters.AddWithValue("event", (object?)waitEvent ?? DBNull.Value);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if ((long)(await waiting.ExecuteScalarAsync())! > 0)
            {
                return;
            }
            await Task.Delay(25);
        }
        Assert.Fail($"No backend of '{applicationName}' waited on a lock.");
    }
}

/// <summary>Serializes every Postgres test class — they share one database.</summary>
[CollectionDefinition("postgres")]
public sealed class PostgresCollection;
