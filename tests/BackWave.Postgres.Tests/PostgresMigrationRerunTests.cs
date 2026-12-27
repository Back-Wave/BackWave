using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The schema version only goes up. A script can run again on a schema that already has its objects: an
/// older node that runs every script stamps the version back, and the next migration runs the scripts above
/// that stamp again. Such a run must leave a later version in place, and must take no table lock that a live
/// node waits for, so that it never deadlocks with the nodes that keep working.
/// </summary>
[Collection("postgres")]
public sealed class PostgresMigrationRerunTests
{
    // Mixed case: a script that looks itself up in the catalog must fold the name the way Postgres does.
    private const string Schema = "bw_Rerun";
    private const string FoldedSchema = "bw_rerun";

    // The lock modes that a node's write (RowExclusiveLock) or read (AccessShareLock) waits for.
    private static readonly string[] NodeBlockingModes = ["ShareLock", "ShareRowExclusiveLock", "ExclusiveLock", "AccessExclusiveLock"];

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<int> Scripts => [.. Enumerable.Range(1, PostgresMigrator.ExpectedSchemaVersion)];

    public static TheoryData<int, bool> SetBackVersions()
    {
        var data = new TheoryData<int, bool>();
        foreach (var version in Enumerable.Range(1, PostgresMigrator.ExpectedSchemaVersion - 1))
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
        await using var dataSource = await FreshSchemaAsync();
        await RunScriptsAsync(dataSource, 1, script - 1);
        if (script > 1)
        {
            await StampAsync(dataSource, PostgresMigrator.ExpectedSchemaVersion + 1);
        }

        await RunScriptsAsync(dataSource, script, script);

        Assert.Equal(script > 1 ? PostgresMigrator.ExpectedSchemaVersion + 1 : 1, await VersionAsync(dataSource));
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task AScriptThatRunsAgain_LeavesALaterVersion_AndTakesNoLockANodeWaitsFor(int script)
    {
        await using var dataSource = await CurrentSchemaAsync();
        await StampAsync(dataSource, PostgresMigrator.ExpectedSchemaVersion + 1);

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, ScriptSql(script));
        var held = await HeldAsync(connection, transaction);
        var version = await VersionAsync(connection, transaction);
        await transaction.RollbackAsync();

        Assert.Empty(held.Where(lock_ => NodeBlockingModes.Contains(lock_.Mode)).Select(lock_ => $"{lock_.Mode} on {lock_.Relation}"));
        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion + 1, version);
    }

    // The recovery after an older node set the version back: the scripts above that stamp run again while a
    // node holds a write open on every table. Nothing the run does waits for that node.
    [Theory]
    [MemberData(nameof(SetBackVersions))]
    public async Task AMigrationAfterAnOlderNodeSetTheVersionBack_FinishesWhileANodeHoldsAWriteOnEveryTable(int setBackTo, bool coordinate)
    {
        await using var dataSource = await CurrentSchemaAsync();
        await StampAsync(dataSource, setBackTo);
        await RefuseALowerStampAsync(dataSource);

        await using var node = await dataSource.OpenConnectionAsync();
        await using var write = await node.BeginTransactionAsync();
        var tables = string.Join(", ", (await TablesAsync(dataSource)).Select(table => $"{Schema}.{table}"));
        await ExecuteAsync(node, write, $"LOCK TABLE {tables} IN ROW EXCLUSIVE MODE");

        await PostgresMigrator.MigrateAsync(dataSource, Schema, coordinate).WaitAsync(TimeSpan.FromSeconds(30));
        await write.CommitAsync();

        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await VersionAsync(dataSource));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationOnANewerSchema_NeverWritesALowerVersion(bool coordinate)
    {
        await using var dataSource = await CurrentSchemaAsync();
        await StampAsync(dataSource, PostgresMigrator.ExpectedSchemaVersion + 1);
        await RefuseALowerStampAsync(dataSource);

        await PostgresMigrator.MigrateAsync(dataSource, Schema, coordinate);

        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion + 1, await VersionAsync(dataSource));
    }

    // Live nodes claim and finish jobs while the version is set back and the migration runs again. Every node
    // operation and the migration succeed: a deadlock would fail one of them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMigrationAfterAnOlderNodeSetTheVersionBack_RunsBesideALiveClaimLoop(bool coordinate)
    {
        await using var dataSource = await CurrentSchemaAsync();
        var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = PostgresTestDatabase.ConnectionString,
            SchemaName = Schema,
        });
        await using var _ = store;
        using var stop = new CancellationTokenSource();
        var nodes = Enumerable.Range(0, 4).Select(node => Task.Run(() => ClaimLoopAsync(store, $"rerun-node-{node}", stop.Token))).ToArray();
        await Task.Delay(200);

        for (var setBackTo = 1; setBackTo < PostgresMigrator.ExpectedSchemaVersion; setBackTo++)
        {
            await StampAsync(dataSource, setBackTo);
            await PostgresMigrator.MigrateAsync(dataSource, Schema, coordinate).WaitAsync(TimeSpan.FromSeconds(30));
        }

        await stop.CancelAsync();
        var finished = await Task.WhenAll(nodes);
        Assert.All(finished, count => Assert.True(count > 0));
        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await VersionAsync(dataSource));
    }

    private static async Task<int> ClaimLoopAsync(PostgresJobStore store, string workerId, CancellationToken stop)
    {
        var finished = 0;
        while (!stop.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "rerun", "{}"u8.ToArray(), "default", now), now: now);
            var claimed = await store.ClaimAsync(new ClaimRequest(workerId, ["default"], 4, TimeSpan.FromMinutes(1), now));
            foreach (var job in claimed)
            {
                await store.ReportOutcomeAsync(job.JobId, workerId, job.Attempt, new JobOutcome.Success(), now);
                finished++;
            }
        }
        return finished;
    }

    private static async Task<NpgsqlDataSource> FreshSchemaAsync()
    {
        var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await drop.ExecuteNonQueryAsync();
        return dataSource;
    }

    private static async Task<NpgsqlDataSource> CurrentSchemaAsync()
    {
        var dataSource = await FreshSchemaAsync();
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        return dataSource;
    }

    private static string ScriptSql(int script)
    {
        var assembly = typeof(PostgresMigrator).Assembly;
        var name = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ElementAt(script - 1);
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return new SchemaRewriter(Schema).Rewrite(reader.ReadToEnd());
    }

    private static async Task RunScriptsAsync(NpgsqlDataSource dataSource, int first, int last)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var script = first; script <= last; script++)
        {
            await ExecuteAsync(connection, null, ScriptSql(script));
        }
    }

    // A trigger that fails any write of a lower version, so a stamp that goes down at any point of a run fails it.
    private static async Task RefuseALowerStampAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, null,
            $"""
            CREATE FUNCTION {Schema}.refuse_lower_stamp() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.version < OLD.version THEN
                    RAISE EXCEPTION 'schema version set back from % to %', OLD.version, NEW.version;
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER refuse_lower_stamp BEFORE UPDATE ON {Schema}.schema_version
                FOR EACH ROW EXECUTE FUNCTION {Schema}.refuse_lower_stamp();
            """);
    }

    private static async Task StampAsync(NpgsqlDataSource dataSource, int version)
    {
        await using var command = dataSource.CreateCommand($"UPDATE {Schema}.schema_version SET version = {version}");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<string>> TablesAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = @schema AND c.relkind = 'r' ORDER BY c.relname");
        command.Parameters.AddWithValue("schema", FoldedSchema);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private static async Task<IReadOnlyList<(string Relation, string Mode)>> HeldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname, l.mode
            FROM pg_locks l
            JOIN pg_class c ON c.oid = l.relation
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE l.pid = pg_backend_pid() AND l.granted AND n.nspname = @schema
            """, connection, transaction);
        command.Parameters.AddWithValue("schema", FoldedSchema);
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
        await using var connection = await dataSource.OpenConnectionAsync();
        return await VersionAsync(connection, null);
    }

    private static async Task<int> VersionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        await using var command = new NpgsqlCommand($"SELECT version FROM {Schema}.schema_version", connection, transaction);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }
}
