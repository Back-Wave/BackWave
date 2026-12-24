using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The dockerized test database (docker compose up -d oracle). Migrates once per run, then deletes every
/// row between tests so each test sees a fresh store. The wipe is a single anonymous PL/SQL block - ODP.NET
/// sends one statement per round-trip, so the DELETEs cannot be semicolon-batched into one command text.
/// </summary>
public static class OracleTestDatabase
{
    public static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_DSN")
        ?? "User Id=backwave;Password=backwave;Data Source=localhost:15210/FREEPDB1;";

    // Privileged login used to create and drop the per-class test users. A schema is a user on Oracle, so
    // the isolated test schemas (bw_migtest, bw_alt) are provisioned via SYSTEM. Defaults to SYSTEM on the
    // same service as the base DSN, matching the torture target's provisioning.
    public static readonly string SystemConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_SYSTEM_DSN")
        ?? new OracleConnectionStringBuilder(ConnectionString) { UserID = "SYSTEM", Password = "backwave" }.ConnectionString;

    // SYSDBA login used to grant EXECUTE ON SYS.DBMS_ALERT to the test user (see EnsureAlertAccessAsync).
    // A revoke can only be issued by the grantor, and OracleWakeUpHintTests revokes through this same
    // string, so the bootstrap grant must come from sys as well - a grant made by SYSTEM is not revocable
    // here and raises ORA-01927.
    public static readonly string SysConnectionString =
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_SYS_DSN")
        ?? new OracleConnectionStringBuilder(ConnectionString)
        {
            UserID = "sys",
            Password = "backwave",
            DBAPrivilege = "SYSDBA",
        }.ConnectionString;

    // The account the store connects as. DBMS_ALERT is granted to it, and the wake-hint tests revoke from it.
    public static readonly string AppUser = new OracleConnectionStringBuilder(ConnectionString).UserID;

    // Oracle Free accepts the schema's own name as its password. A database whose password profile rejects
    // that (the Oracle 19c Autonomous image in oracle-19c.yml) sets one that passes.
    public static string SchemaPassword(string schema) =>
        Environment.GetEnvironmentVariable("BACKWAVE_ORACLE_SCHEMA_PASSWORD") ?? schema;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _migrated;

    // FK-safe order: job_parents references jobs and the reservation lines reference the reservations without
    // ON DELETE CASCADE, so children go first. Every other child either cascades or is deleted here
    // explicitly, so a plain DELETE per table is enough. The two one-row tables go back to their seed.
    private const string WipeBlock =
        """
        BEGIN
            DELETE FROM backwave.state_blobs;
            DELETE FROM backwave.agent_run_attributes;
            DELETE FROM backwave.agent_run_continuations;
            DELETE FROM backwave.agent_runs;
            DELETE FROM backwave.agent_signals;
            DELETE FROM backwave.agent_holds;
            DELETE FROM backwave.agent_timeouts;
            DELETE FROM backwave.agent_inboxes;
            DELETE FROM backwave.agent_taken_keys;
            DELETE FROM backwave.agent_controls;
            DELETE FROM backwave.agent_audit;
            DELETE FROM backwave.agent_audit_run_attributes;
            DELETE FROM backwave.agent_audit_approvals;
            DELETE FROM backwave.agent_audit_holds;
            DELETE FROM backwave.agent_audit_exporters;
            DELETE FROM backwave.agent_budget_reservation_lines;
            DELETE FROM backwave.agent_budget_reservations;
            DELETE FROM backwave.agent_budgets;
            UPDATE backwave.agent_control_epoch SET epoch = 0;
            UPDATE backwave.agent_audit_horizon SET epoch = 0, candidate_pos = NULL, horizon_pos = 0;
            DELETE FROM backwave.workflow_edges;
            DELETE FROM backwave.job_parents;
            DELETE FROM backwave.job_tags;
            DELETE FROM backwave.job_transitions;
            DELETE FROM backwave.observer_dead_letters;
            DELETE FROM backwave.observer_deliveries;
            DELETE FROM backwave.observers;
            DELETE FROM backwave.jobs;
            DELETE FROM backwave.workflows;
            DELETE FROM backwave.schedules;
            DELETE FROM backwave.queue_limits;
            DELETE FROM backwave.queue_locks;
            DELETE FROM backwave.operator_audit;
            DELETE FROM backwave.pumps;
            DELETE FROM backwave.purge_walks;
        END;
        """;

    public static async ValueTask<OracleJobStore> CreateFreshStoreAsync(
        JobHistoryPolicy historyPolicy = JobHistoryPolicy.TransitionsAndFailureDetail)
    {
        await Gate.WaitAsync();
        try
        {
            if (!_migrated)
            {
                try
                {
                    await OracleMigrator.MigrateAsync(ConnectionString);
                }
                catch (OracleException exception)
                {
                    throw new InvalidOperationException(
                        "Oracle is not reachable. Start it with: docker compose up -d oracle", exception);
                }
                await EnsureAlertAccessAsync();
                await EnsureRoundTripStatsAccessAsync();
                _migrated = true;
            }

            await using var connection = new OracleConnection(ConnectionString);
            await connection.OpenAsync();
            await using var wipe = connection.CreateCommand();
            wipe.CommandText = WipeBlock;
            await wipe.ExecuteNonQueryAsync();
        }
        finally
        {
            Gate.Release();
        }

        return new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = ConnectionString,
            HistoryPolicy = historyPolicy,
        });
    }

    /// <summary>
    /// A fresh store that sends wake-up hints. The alert grant is renewed first, because OracleWakeUpHintTests
    /// revokes it.
    /// </summary>
    public static async Task<OracleJobStore> CreateFreshHintedStoreAsync()
    {
        await CreateFreshStoreAsync();
        await EnsureAlertAccessAsync();
        return new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = ConnectionString,
            EnableWakeUpHints = true,
        });
    }

    /// <summary>Opens a connection as the store's user, for a test that holds a transaction or a lock of its own.</summary>
    public static async Task<OracleConnection> OpenAsync()
    {
        var connection = new OracleConnection(ConnectionString);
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
        await using var purge = new OracleCommand(
            """
            BEGIN
                DELETE FROM backwave.jobs WHERE workflow_id = :id;
                DELETE FROM backwave.workflows WHERE workflow_id = :id;
            END;
            """,
            connection) { BindByName = true };
        purge.Parameters.Add(new OracleParameter("id", OracleDbType.Raw) { Size = 16, Value = workflowId.ToByteArray() });
        await purge.ExecuteNonQueryAsync();
    }

    /// <summary>How many inbox rows the run has: 1 from its first signal inbox call until the sweep deletes it.</summary>
    public static async Task<int> InboxRowsAsync(Guid runId)
    {
        await using var connection = await OpenAsync();
        await using var count = new OracleCommand("SELECT COUNT(*) FROM backwave.agent_inboxes WHERE run_id = :runId", connection);
        count.Parameters.Add(new OracleParameter("runId", OracleDbType.Raw) { Size = 16, Value = runId.ToByteArray() });
        return Convert.ToInt32(await count.ExecuteScalarAsync());
    }

    /// <summary>
    /// Grants EXECUTE ON SYS.DBMS_ALERT to the test user, once per run. The image does not grant it, and
    /// OracleWakeUpHintTests revokes it to model a broken alert channel - a revoke of a privilege that was
    /// never granted raises ORA-01927, so the first of those tests to run failed on whichever ran first.
    /// GRANT is idempotent, so a re-run over an already-granted user is a no-op.
    /// </summary>
    public static async Task EnsureAlertAccessAsync()
    {
        await using var sys = new OracleConnection(SysConnectionString);
        await sys.OpenAsync();
        await using var grant = sys.CreateCommand();
        grant.CommandText = $"GRANT EXECUTE ON SYS.DBMS_ALERT TO {AppUser}";
        await grant.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Grants the test user SELECT on the session-statistics views, once per run. The database's own
    /// SQL*Net round-trip counter is the only measurement of round trips that does not come from the
    /// adapter being measured, and OracleLobPrefetchTests reads it to check the LOB prefetch against
    /// ground truth. A stock image grants none of these to an application user.
    /// </summary>
    public static async Task EnsureRoundTripStatsAccessAsync()
    {
        await using var sys = new OracleConnection(SysConnectionString);
        await sys.OpenAsync();
        foreach (var view in new[] { "V_$SESSTAT", "V_$STATNAME", "V_$SESSION", "V_$MYSTAT" })
        {
            await using var grant = sys.CreateCommand();
            grant.CommandText = $"GRANT SELECT ON SYS.{view} TO {AppUser}";
            await grant.ExecuteNonQueryAsync();
        }
    }

    // Drops the schema's user (with every object it owns) and recreates it empty, so the next test boots
    // against a genuinely fresh schema. Idempotent: a first run against a never-created user swallows
    // ORA-01918 (user does not exist). RESOURCE plus UNLIMITED TABLESPACE lets a migration create objects.
    public static async Task ResetUserAsync(string schema)
    {
        await using var admin = new OracleConnection(SystemConnectionString);
        await admin.OpenAsync();

        await DropUserCoreAsync(admin, schema);

        await using (var create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE USER {schema} IDENTIFIED BY \"{SchemaPassword(schema)}\"";
            await create.ExecuteNonQueryAsync();
        }

        await using var grant = admin.CreateCommand();
        grant.CommandText = $"GRANT CONNECT, RESOURCE, UNLIMITED TABLESPACE TO {schema}";
        await grant.ExecuteNonQueryAsync();
    }

    // Drops the schema's user (with every object it owns), tolerating a not-yet-created user. Used for
    // end-of-suite teardown so provisioned users do not linger in the shared container.
    public static async Task DropUserAsync(string schema)
    {
        await using var admin = new OracleConnection(SystemConnectionString);
        await admin.OpenAsync();
        await DropUserCoreAsync(admin, schema);
    }

    private static async Task DropUserCoreAsync(OracleConnection admin, string schema)
    {
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP USER {schema} CASCADE";

        // After a 16-session storm the prior user's server-side sessions are reaped asynchronously by PMON,
        // so the DROP can briefly raise ORA-01940 (cannot drop a user that is currently connected). Poll a
        // bounded number of times while the sessions clear, then give up rather than loop unbounded.
        const int maxAttempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await drop.ExecuteNonQueryAsync();
                return;
            }
            catch (OracleException exception) when (exception.Number == 1918)
            {
                // The user does not exist yet; nothing to drop.
                return;
            }
            catch (OracleException exception) when (exception.Number == 1940 && attempt < maxAttempts)
            {
                // A session is still being reaped; wait briefly and retry the drop.
                await Task.Delay(500);
            }
        }
    }
}

/// <summary>Serializes every Oracle test class - they share one database.</summary>
[CollectionDefinition("oracle")]
public sealed class OracleCollection;
