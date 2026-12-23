using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

[Collection("postgres")]
public sealed class PostgresAuditApproverMigrationTests
{
    private const string Schema = "bw_audit_approver";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AV7Database_MigratesToV8_AV7NodeStillWritesToIt_AndV7RecordsReadBackWithNoApprover()
    {
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await ExecuteAsync(dataSource, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await PostgresMigrator.MigrateAsync(dataSource, Schema);
        await DowngradeToV7Async(dataSource);
        var runId = Guid.NewGuid();
        var before = Guid.NewGuid();
        await InsertAsV7Async(dataSource, before, runId);

        await PostgresMigrator.MigrateAsync(dataSource, Schema);

        var after = Guid.NewGuid();
        await InsertAsV7Async(dataSource, after, runId);
        var store = new PostgresJobStore(new PostgresStoreOptions { ConnectionString = PostgresTestDatabase.ConnectionString, SchemaName = Schema });
        var approved = new GovernanceRecord
        {
            RecordId = Guid.NewGuid(),
            Kind = GovernanceRecordKind.EffectDecision,
            RunId = runId,
            Actor = "svc:support",
            Approver = "bob",
            Decision = GovernanceDecision.Allow,
        };
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([approved], T0));

        var rows = await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId });
        Assert.Equal(
            [(before, "carol", null), (after, "carol", null), (approved.RecordId, "svc:support", "bob")],
            rows.Select(r => (r.Record.RecordId, r.Record.Actor, r.Record.Approver)));
        Assert.Equal(PostgresMigrator.ExpectedSchemaVersion, await ScalarAsync(dataSource, $"SELECT version FROM {Schema}.schema_version"));
        await ExecuteAsync(dataSource, $"DROP SCHEMA {Schema} CASCADE");
    }

    private static Task DowngradeToV7Async(NpgsqlDataSource dataSource)
        => ExecuteAsync(dataSource, $"ALTER TABLE {Schema}.agent_audit DROP COLUMN approver; UPDATE {Schema}.schema_version SET version = 7");

    private static async Task InsertAsV7Async(NpgsqlDataSource dataSource, Guid recordId, Guid runId)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            INSERT INTO {Schema}.agent_audit (record_id, kind, recorded_at, run_id, actor_kind, actor, policy_version, decision)
            VALUES (@record, 1, @at, @run, 1, 'carol', NULL, 0)
            """);
        command.Parameters.AddWithValue("record", recordId);
        command.Parameters.AddWithValue("at", T0.UtcTicks);
        command.Parameters.AddWithValue("run", runId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
