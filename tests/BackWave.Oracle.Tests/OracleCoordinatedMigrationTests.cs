using System.Transactions;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// Coordinated migration (ADR 0046): an Oracle fleet cold-booting with AutoMigrate on must be safe under
/// true concurrency - several Nodes apply the schema at once and converge on one current schema, with no
/// error and exactly one schema_version row. Proven by a concurrent-boot storm against a fresh schema
/// (teeth) and a storm against an already-current schema (steady state).
///
/// A schema is a user on Oracle, so the storm runs under its own dedicated bw_migtest user/schema,
/// provisioned via SYSTEM the same way the torture target isolates itself, and never touches the shared
/// backwave schema the other tests own.
///
/// Note on the negative control: the Postgres and SQL Server suites also run a coordinate:false control
/// that reproduces the first-boot DDL race their coordination lock exists to serialize away. The Oracle
/// migrator takes its lock with coordinate:false too, so the storm test asserts that the first-boot storm
/// converges there as well.
/// </summary>
[Collection("oracle")]
public sealed class OracleCoordinatedMigrationTests : IAsyncLifetime
{
    // A user/schema of its own so the storm can DROP/CREATE freely without disturbing the shared 'backwave'
    // schema every other Oracle test uses.
    private const string Schema = "bw_migtest";
    private const int Fleet = 16;

    private static readonly string BaseConnectionString = OracleTestDatabase.ConnectionString;

    // The storm connection: the same service as the base DSN, but as the isolated bw_migtest user. Pooling
    // is off so no session lingers in a pool to block the DROP USER between tests.
    private static readonly string MigrationConnectionString =
        new OracleConnectionStringBuilder(BaseConnectionString)
        {
            UserID = Schema,
            Password = OracleTestDatabase.SchemaPassword(Schema),
            Pooling = false,
        }.ConnectionString;

    // Fires K migrators as simultaneously as possible (a barrier releases them together) and returns each
    // task's outcome - null on success, the thrown exception otherwise.
    private static async Task<Exception?[]> StormAsync(bool coordinate)
    {
        using var barrier = new Barrier(Fleet);
        var tasks = Enumerable.Range(0, Fleet).Select(_ => Task.Run(async () =>
        {
            barrier.SignalAndWait();
            try
            {
                // The coordinated path calls the migrator directly, so the storm proves its own retry.
                if (coordinate)
                {
                    await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
                }
                else
                {
                    await MigrateUncoordinatedRidingOutTransientFaultsAsync();
                }
                return (Exception?)null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        })).ToArray();

        return await Task.WhenAll(tasks);
    }

    // The coordinate:false path strips the migrator's own transient retry, so a cold-boot listener-handoff
    // fault (ORA-12518, ORA-12570, and the rest of the connectivity set) or a deadlock between two nodes
    // that create the same object (ORA-04020) can surface here - unrelated to the guarded-DDL convergence
    // this test proves. Ride those out with a bounded retry, as the coordinated path does. Any other error
    // (a real convergence fault such as ORA-00955 or ORA-00001) propagates unchanged and fails the storm.
    private static async Task MigrateUncoordinatedRidingOutTransientFaultsAsync()
    {
        const int maxAttempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema, coordinate: false);
                return;
            }
            catch (OracleException exception)
                when (OracleMigrator.IsTransient(exception.Number) && attempt < maxAttempts)
            {
                await Task.Delay(250);
            }
        }
    }

    private static async Task<int> SchemaVersionRowCountAsync()
    {
        await using var connection = new OracleConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT count(*) FROM {Schema}.schema_version";
        return Convert.ToInt32(await count.ExecuteScalarAsync());
    }

    private static async Task<int> DeployedVersionAsync()
    {
        await using var connection = new OracleConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await using var version = connection.CreateCommand();
        version.CommandText = $"SELECT version FROM {Schema}.schema_version FETCH FIRST 1 ROW ONLY";
        return Convert.ToInt32(await version.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ConcurrentFirstMigration_AllSucceed_ExactlyOneSchemaVersionRow()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);

        var outcomes = await StormAsync(coordinate: true);

        Assert.All(outcomes, outcome => Assert.Null(outcome));
        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    [Fact]
    public async Task ConcurrentBootAgainstCurrentSchema_AllNoOp()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);

        // Every Node in this storm should find the schema current and return - no error, no second
        // schema_version row.
        var outcomes = await StormAsync(coordinate: true);

        Assert.All(outcomes, outcome => Assert.Null(outcome));
        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    [Fact]
    public async Task MigratingAgainAfterACrashBeforeTheV4Stamp_LeavesTheCurrentVersionAndThePumpsTable()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var connection = new OracleConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await using (var unstamp = connection.CreateCommand())
        {
            unstamp.CommandText = $"UPDATE {Schema}.schema_version SET version = 3";
            await unstamp.ExecuteNonQueryAsync();
        }

        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);

        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
        await using var pumps = connection.CreateCommand();
        pumps.CommandText = $"SELECT count(*) FROM {Schema}.pumps";
        Assert.Equal(0, Convert.ToInt32(await pumps.ExecuteScalarAsync()));
    }

    // Oracle analog of the siblings' negative control: the migrator takes its lock with coordinate:false too,
    // so the same first-boot storm converges with no error and exactly one schema_version row.
    [Fact]
    public async Task UncoordinatedFirstBootStorm_StillConverges_OnOracle()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);

        var outcomes = await StormAsync(coordinate: false);

        Assert.All(outcomes, outcome => Assert.Null(outcome));
        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    // The interleaving behind the storm's ORA-00001, held still. One Node's seed INSERT reads an empty
    // schema_version and then waits on the row another Node is seeding. That other Node seeds and stamps v2
    // before the waiter resumes, so key 1 is free again when the waiter inserts it. A second row then fails
    // every later stamp, on every boot.
    [Fact]
    public async Task SeedThatWaitsOutAnotherNodesSeedAndStamp_StillConverges_OnOneSchemaVersionRow()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var otherNode = new OracleConnection(MigrationConnectionString);
        await otherNode.OpenAsync();
        await ExecuteAsync(otherNode, null, $"DELETE FROM {Schema}.schema_version");
        await using var seedAndStamp = otherNode.BeginTransaction();
        await ExecuteAsync(otherNode, seedAndStamp, $"INSERT INTO {Schema}.schema_version (version) VALUES (1)");

        var migration = Task.Run(() => OracleMigrator.MigrateAsync(MigrationConnectionString, Schema));
        await WaitUntilAMigratorWaitsOnALockAsync();
        await ExecuteAsync(
            otherNode, seedAndStamp, $"UPDATE {Schema}.schema_version SET version = 2 WHERE version < 2");
        await seedAndStamp.CommitAsync();
        await migration;

        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    // The rows that race leaves behind, v1 and v2, fail every later stamp. A database an earlier build left
    // that way converges on the next boot.
    [Theory]
    [InlineData(2)]
    [InlineData(OracleMigrator.ExpectedSchemaVersion)]
    public async Task MigratingOverTheSecondRowThatRaceLeft_KeepsOnlyTheNewestRow(int newest)
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var connection = new OracleConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, null, $"UPDATE {Schema}.schema_version SET version = {newest}");
        await ExecuteAsync(connection, null, $"INSERT INTO {Schema}.schema_version (version) VALUES (1)");

        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);

        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    // A boot behind a session that holds a write on schema_version open, such as an operator's manual
    // UPDATE, fails with an error that names the table instead of waiting with no end.
    [Fact]
    public async Task MigratingBehindAnUncommittedWriteOnSchemaVersion_FailsClearly_InsteadOfHanging()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var operatorSession = new OracleConnection(MigrationConnectionString);
        await operatorSession.OpenAsync();
        await ExecuteAsync(operatorSession, null, $"UPDATE {Schema}.schema_version SET version = 9");
        await using var openWrite = operatorSession.BeginTransaction();
        await ExecuteAsync(operatorSession, openWrite, $"UPDATE {Schema}.schema_version SET version = version");

        var failure = await Assert.ThrowsAsync<OracleException>(
            () => OracleMigrator.MigrateAsync(MigrationConnectionString, Schema).WaitAsync(TimeSpan.FromSeconds(90)));

        Assert.Equal(20291, failure.Number);
        Assert.Contains($"{Schema}.schema_version", failure.Message, StringComparison.Ordinal);
        await openWrite.RollbackAsync();
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    // Two Nodes that run DDL on one table at once can deadlock on Oracle's library cache, and Oracle 19c does
    // not always break that deadlock: the boot then hangs. An open write holds one migrator inside its
    // ALTER TABLE (a TX wait), and the other must wait for its turn (a TM wait) and run no DDL of its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondMigrator_WaitsItsTurn_WhileTheFirstRunsDdl(bool coordinate)
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var liveNode = new OracleConnection(MigrationConnectionString);
        await liveNode.OpenAsync();
        await ExecuteAsync(liveNode, null, $"ALTER TABLE {Schema}.purge_walks DROP (wrapped_cutoff)");
        await ExecuteAsync(liveNode, null, $"UPDATE {Schema}.schema_version SET version = 8");
        await using var openWrite = liveNode.BeginTransaction();
        await ExecuteAsync(liveNode, openWrite,
            $"INSERT INTO {Schema}.purge_walks (state_class, terminal_at, sequence, latest_cutoff, stalls) " +
            "VALUES (3, SYSTIMESTAMP, 1, SYSTIMESTAMP, 0)");

        var migrations = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(() => OracleMigrator.MigrateAsync(MigrationConnectionString, Schema, coordinate)))
            .ToArray();
        await WaitUntilAMigratorWaitsOnALockAsync("enq: TX%");
        await WaitUntilAMigratorWaitsOnALockAsync("enq: TM%");
        await openWrite.RollbackAsync();
        await Task.WhenAll(migrations);

        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    // ODP.NET does not cut a lock wait short on a cancel, so a host stop must not depend on the lock's holder.
    [Fact]
    public async Task AMigratorThatWaitsItsTurn_StopsOnACancel_WhileTheLockStaysHeld()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var holder = new OracleConnection(MigrationConnectionString);
        await holder.OpenAsync();
        await ExecuteAsync(holder, null, $"UPDATE {Schema}.schema_version SET version = 9");
        await using var held = holder.BeginTransaction();
        await ExecuteAsync(holder, held, $"LOCK TABLE {Schema}.migration_lock IN EXCLUSIVE MODE");
        using var cancel = new CancellationTokenSource();

        var migration = Task.Run(() => OracleMigrator.MigrateAsync(MigrationConnectionString, Schema, cancellationToken: cancel.Token));
        await WaitUntilAMigratorWaitsOnALockAsync("enq: TM%");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration.WaitAsync(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task ANodeOnACurrentSchema_DoesNotWaitForTheMigrationLock()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var holder = new OracleConnection(MigrationConnectionString);
        await holder.OpenAsync();
        await using var held = holder.BeginTransaction();
        await ExecuteAsync(holder, held, $"LOCK TABLE {Schema}.migration_lock IN EXCLUSIVE MODE");

        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema).WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task MigratingInsideATransactionScope_CreatesTheSchema()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        }

        Assert.Equal(OracleMigrator.ExpectedSchemaVersion, await DeployedVersionAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationOnANewerSchema_NeverWritesALowerVersion(bool coordinate)
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema);
        await using var connection = new OracleConnection(MigrationConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, null, $"UPDATE {Schema}.schema_version SET version = {OracleMigrator.ExpectedSchemaVersion + 1}");
        await ExecuteAsync(connection, null,
            $"""
            CREATE TRIGGER {Schema}.refuse_lower_stamp BEFORE UPDATE ON {Schema}.schema_version FOR EACH ROW
            WHEN (NEW.version < OLD.version)
            BEGIN
                RAISE_APPLICATION_ERROR(-20440, 'schema version set back');
            END;
            """);

        await OracleMigrator.MigrateAsync(MigrationConnectionString, Schema, coordinate);

        Assert.Equal(1, await SchemaVersionRowCountAsync());
        Assert.Equal(OracleMigrator.ExpectedSchemaVersion + 1, await DeployedVersionAsync());
    }

    private static async Task ExecuteAsync(OracleConnection connection, OracleTransaction? transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    // Polls until a session of the storm user is waiting on a row or table lock now, so the step after it
    // runs while the migrator is blocked. v$session keeps a session's last event after the wait ends, so
    // the poll also requires state WAITING. Fails the test after 30 seconds.
    private static async Task WaitUntilAMigratorWaitsOnALockAsync(string eventPattern = "enq: T%")
    {
        await using var admin = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await admin.OpenAsync();
        await using var waiting = admin.CreateCommand();
        waiting.CommandText =
            $"SELECT count(*) FROM v$session WHERE username = '{Schema.ToUpperInvariant()}' " +
            $"AND state = 'WAITING' AND event LIKE '{eventPattern}'";
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (Convert.ToInt32(await waiting.ExecuteScalarAsync()) == 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"No migrator session waited on '{eventPattern}' within 30 seconds.");
            }
            await Task.Delay(50);
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // Drop the storm's user at end of suite so bw_migtest and every object it owns do not linger in the
    // shared container.
    public Task DisposeAsync() => OracleTestDatabase.DropUserAsync(Schema);
}
