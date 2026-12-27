using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using BackWave.Oracle;
using BackWave.Postgres;
using BackWave.Sqlite;
using BackWave.SqlServer;

namespace BackWave.SchemaGate.Tests;

/// <summary>
/// The additive-first schema-diff gate (ADR 0038, issue 0202) as a deterministic PR-battery test.
/// Diffs each adapter's shipped migration scripts and fails on any non-additive DDL that would break
/// an N-1 binary during a rolling deploy. No database, no Docker — pure resource reads + string
/// classification, so it runs on every PR.
/// </summary>
public sealed partial class SchemaGateTests
{
    // Each adapter's assembly, reached through a type it ships, so the gate reads the SAME embedded
    // scripts the migrator runs. SQLite is here too: its consolidated v1 script plus its incremental
    // steps, inspected with zero extra wiring.
    public static TheoryData<string, Assembly> Adapters() => new()
    {
        { "Postgres", typeof(PostgresMigrator).Assembly },
        { "SqlServer", typeof(SqlServerMigrator).Assembly },
        { "Sqlite", typeof(SqliteMigrator).Assembly },
        { "Oracle", typeof(OracleMigrator).Assembly },
    };

    [Theory]
    [MemberData(nameof(Adapters))]
    public void EveryShippedMigrationIsAdditive(string adapter, Assembly adapterAssembly)
    {
        var scripts = SchemaScripts.Load(adapterAssembly);
        Assert.NotEmpty(scripts); // a wiring smoke-check: the resources are actually reachable

        var findings = new List<string>();
        foreach (var script in scripts)
        {
            foreach (var change in AdditiveSchemaGate.Inspect(script.Sql))
            {
                findings.Add($"{adapter} {script.ResourceName} (v{script.Version}): {change.Kind} — {Excerpt(change.Statement)}");
            }
        }

        Assert.True(
            findings.Count == 0,
            $"Non-additive DDL breaks the ADR 0038 N-1 mixed-fleet contract. Land the destructive change in a " +
            $"LATER release; keep this one additive-first. Findings:{Environment.NewLine}{string.Join(Environment.NewLine, findings)}");
    }

    // Two branches can each add a script for the same next version under different names, and git merges both
    // without a conflict. A database already stamped with that version then never runs the second script. Each
    // script's number must be its place in the run order, each later script must stamp that number, and the count
    // must be the version the migrator requires.
    [Theory]
    [MemberData(nameof(Adapters))]
    public void EachScriptNumber_IsItsVersion_AndStampsIt_AndTheLastIsTheExpectedVersion(string adapter, Assembly adapterAssembly)
    {
        var scripts = SchemaScripts.Load(adapterAssembly);

        Assert.Equal(
            scripts.Select(script => script.Version),
            scripts.Select(script => int.Parse(ScriptNumber().Match(script.ResourceName).Groups[1].Value, CultureInfo.InvariantCulture)));
        Assert.All(scripts.Skip(1), script => Assert.Equal(
            script.Version, int.Parse(StampedVersion().Match(script.Sql).Groups[1].Value, CultureInfo.InvariantCulture)));
        Assert.Equal(ExpectedVersion(adapter), scripts.Count);
    }

    // The migrator skips each script at or below the stamped version, but a node of an older release, or a run by
    // hand, can still run a script on a schema stamped past it. Every stamp then has to leave a later version in
    // place: SET version = N WHERE version < N.
    [Theory]
    [MemberData(nameof(Adapters))]
    public void EveryStamp_OnlyRaisesTheVersion(string adapter, Assembly adapterAssembly)
    {
        var unguarded = SchemaScripts.Load(adapterAssembly).Skip(1)
            .SelectMany(script => Stamp().Matches(script.Sql)
                .Where(stamp => stamp.Groups["guard"].Value != stamp.Groups["version"].Value)
                .Select(stamp => $"{adapter} {script.ResourceName}: {stamp.Value}"))
            .ToList();

        Assert.True(unguarded.Count == 0, $"Unguarded stamps:{Environment.NewLine}{string.Join(Environment.NewLine, unguarded)}");
    }

    private static int ExpectedVersion(string adapter) => adapter switch
    {
        "Postgres" => PostgresMigrator.ExpectedSchemaVersion,
        "SqlServer" => SqlServerMigrator.ExpectedSchemaVersion,
        "Sqlite" => SqliteMigrator.ExpectedSchemaVersion,
        _ => OracleMigrator.ExpectedSchemaVersion,
    };

    [GeneratedRegex(@"\.(\d{4})_[^.]+\.sql$")]
    private static partial Regex ScriptNumber();

    [GeneratedRegex(@"SET version = (\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StampedVersion();

    [GeneratedRegex(@"SET version = (?<version>\d+)(?:\s+WHERE version < (?<guard>\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex Stamp();

    [Fact]
    public void Sqlite_ShipsOneIncrementalStepPerVersion_InVersionOrder()
    {
        var scripts = SchemaScripts.Load(typeof(SqliteMigrator).Assembly);
        Assert.Equal(SqliteMigrator.ExpectedSchemaVersion, scripts.Count);

        var transitionPosition = scripts[1];
        Assert.EndsWith("0002_transition_position.sql", transitionPosition.ResourceName, StringComparison.Ordinal);
        Assert.Contains(
            "CREATE TABLE IF NOT EXISTS backwave_transition_position", transitionPosition.Sql, StringComparison.Ordinal);

        var retryCause = scripts[2];
        Assert.EndsWith("0003_retry_cause.sql", retryCause.ResourceName, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN retry_cause INTEGER NULL", retryCause.Sql, StringComparison.Ordinal);

        var auditDetail = scripts[3];
        Assert.EndsWith("0004_audit_detail.sql", auditDetail.ResourceName, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN detail TEXT NULL", auditDetail.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 4 WHERE version < 4;", auditDetail.Sql, StringComparison.Ordinal);

        var pumpStatus = scripts[4];
        Assert.EndsWith("0005_pump_status.sql", pumpStatus.ResourceName, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS backwave_pumps", pumpStatus.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 5 WHERE version < 5;", pumpStatus.Sql, StringComparison.Ordinal);

        var workflowCancel = scripts[5];
        Assert.EndsWith("0006_workflow_cancel.sql", workflowCancel.ResourceName, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN cancelled_at INTEGER NULL", workflowCancel.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 6 WHERE version < 6;", workflowCancel.Sql, StringComparison.Ordinal);

        var agents = scripts[6];
        Assert.EndsWith("0007_agents.sql", agents.ResourceName, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS backwave_agent_audit", agents.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 7 WHERE version < 7;", agents.Sql, StringComparison.Ordinal);

        var purgeWalks = scripts[7];
        Assert.EndsWith("0008_purge_walks.sql", purgeWalks.ResourceName, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS backwave_purge_walks", purgeWalks.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 8 WHERE version < 8;", purgeWalks.Sql, StringComparison.Ordinal);

        var purgeWalkWrap = scripts[8];
        Assert.EndsWith("0009_purge_walk_wrap.sql", purgeWalkWrap.ResourceName, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN wrapped_cutoff INTEGER NULL", purgeWalkWrap.Sql, StringComparison.Ordinal);
        Assert.Contains("UPDATE backwave_schema_version SET version = 9 WHERE version < 9;", purgeWalkWrap.Sql, StringComparison.Ordinal);

        var budgetHold = scripts[^1];
        Assert.EndsWith("0010_run_summary_budget_hold.sql", budgetHold.ResourceName, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN budget_hold_effect TEXT NULL", budgetHold.Sql, StringComparison.Ordinal);
        Assert.Contains(
            $"UPDATE backwave_schema_version SET version = {SqliteMigrator.ExpectedSchemaVersion} WHERE version < {SqliteMigrator.ExpectedSchemaVersion};",
            budgetHold.Sql, StringComparison.Ordinal);
    }

    // ---- Sabotage self-tests: prove the gate turns RED on a synthetic non-additive migration. ----
    // The synthetic pairs are kept INLINE here — never added to a shipped Schema folder.

    [Fact]
    public void Sabotage_DropColumn_IsFlagged()
    {
        const string migration = """
            -- synthetic v9: hand-broken, drops a populated column an N-1 writer still fills.
            ALTER TABLE backwave.jobs DROP COLUMN payload;
            UPDATE backwave.schema_version SET version = 9;
            """;

        var changes = AdditiveSchemaGate.Inspect(migration);
        Assert.Contains(changes, c => c.Kind == SchemaChangeKind.DropColumn);
    }

    [Fact]
    public void Sabotage_DropTable_IsFlagged()
    {
        const string migration = "DROP TABLE backwave.job_tags; UPDATE backwave.schema_version SET version = 9;";
        Assert.Contains(AdditiveSchemaGate.Inspect(migration), c => c.Kind == SchemaChangeKind.DropTable);
    }

    [Fact]
    public void Sabotage_RenameColumn_IsFlagged()
    {
        Assert.Contains(
            AdditiveSchemaGate.Inspect("ALTER TABLE backwave.jobs RENAME COLUMN queue TO queue_name;"),
            c => c.Kind == SchemaChangeKind.Rename);
        Assert.Contains(
            AdditiveSchemaGate.Inspect("EXEC sp_rename 'backwave.jobs.queue', 'queue_name', 'COLUMN';"),
            c => c.Kind == SchemaChangeKind.Rename);
    }

    [Fact]
    public void Sabotage_NewNotNullColumnWithoutDefault_IsFlagged()
    {
        // PG shape and T-SQL shape (the latter also exercises the EXEC-unwrap path).
        Assert.Contains(
            AdditiveSchemaGate.Inspect("ALTER TABLE backwave.jobs ADD COLUMN tenant text NOT NULL;"),
            c => c.Kind == SchemaChangeKind.NotNullColumnWithoutDefault);
        Assert.Contains(
            AdditiveSchemaGate.Inspect("EXEC('ALTER TABLE backwave.jobs ADD tenant nvarchar(200) NOT NULL');"),
            c => c.Kind == SchemaChangeKind.NotNullColumnWithoutDefault);
    }

    [Fact]
    public void Sabotage_TightenedConstraint_IsFlagged()
    {
        Assert.Contains(
            AdditiveSchemaGate.Inspect("ALTER TABLE backwave.jobs ADD CONSTRAINT ck_queue CHECK (queue <> '');"),
            c => c.Kind == SchemaChangeKind.AddConstraint);
    }

    [Theory]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [ck_queue] CHECK (queue <> '');")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT \"ck_queue\" CHECK (queue <> '');")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT ck$queue CHECK (queue <> '');")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT ck#queue CHECK (queue <> '');")]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [ck_queue]CHECK (queue <> '');")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT \"ck_queue\"CHECK (queue <> '');")]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [ck]]queue] CHECK (queue <> '');")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT \"ck\"\"queue\" CHECK (queue <> '');")]
    public void Sabotage_TightenedConstraint_WithAQuotedOrSpecialName_IsFlagged(string migration)
        => Assert.Contains(AdditiveSchemaGate.Inspect(migration), c => c.Kind == SchemaChangeKind.AddConstraint);

    [Theory]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [df_paused] DEFAULT 0 FOR paused;")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT \"df_paused\" DEFAULT 0 FOR paused;")]
    [InlineData("ALTER TABLE backwave.jobs ADD CONSTRAINT df$paused DEFAULT 0 FOR paused;")]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [df_paused]DEFAULT 0 FOR paused;")]
    [InlineData("ALTER TABLE [backwave].[jobs] ADD CONSTRAINT [df]]paused] DEFAULT 0 FOR paused;")]
    public void Additive_NamedDefault_WithAQuotedOrSpecialName_Passes(string migration)
        => Assert.Empty(AdditiveSchemaGate.Inspect(migration));

    [Fact]
    public void Sabotage_OracleColumnChanges_AreFlagged()
    {
        // The Oracle scripts run each DDL statement through ddl(q'{...}').
        static IReadOnlyList<SchemaChange> Oracle(string ddl) => AdditiveSchemaGate.Inspect($"ddl(q'{{{ddl}}}');");

        Assert.Contains(Oracle("ALTER TABLE backwave.jobs MODIFY (queue NOT NULL)"), c => c.Kind == SchemaChangeKind.AlterColumn);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs MODIFY (queue VARCHAR2(10 CHAR))"), c => c.Kind == SchemaChangeKind.AlterColumn);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs DROP (payload)"), c => c.Kind == SchemaChangeKind.DropColumn);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs SET UNUSED (payload)"), c => c.Kind == SchemaChangeKind.DropColumn);
        Assert.Contains(
            Oracle("ALTER TABLE backwave.jobs ADD (CONSTRAINT ck_queue CHECK (queue <> 'x'))"),
            c => c.Kind == SchemaChangeKind.AddConstraint);
        Assert.Contains(
            Oracle("ALTER TABLE backwave.jobs ADD (tenant VARCHAR2(200 CHAR) NULL, CONSTRAINT ck_tenant CHECK (tenant <> 'x'))"),
            c => c.Kind == SchemaChangeKind.AddConstraint);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs ADD (CHECK (queue <> 'x'))"), c => c.Kind == SchemaChangeKind.AddConstraint);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs ADD UNIQUE (queue)"), c => c.Kind == SchemaChangeKind.AddConstraint);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs DROP PRIMARY KEY"), c => c.Kind == SchemaChangeKind.DropConstraint);
        Assert.Contains(Oracle("ALTER TABLE backwave.jobs ADD (tenant VARCHAR2(200 CHAR) NOT NULL)"), c => c.Kind == SchemaChangeKind.NotNullColumnWithoutDefault);
        Assert.Empty(Oracle("ALTER TABLE backwave.jobs ADD (retry_cause NUMBER(10) NULL)"));
    }

    [Fact]
    public void Additive_NullableAndDefaultedAndNewIndex_Pass()
    {
        // The additive shapes the real scripts use must NOT be flagged.
        Assert.Empty(AdditiveSchemaGate.Inspect("ALTER TABLE backwave.jobs ADD COLUMN output bytea NULL;"));
        Assert.Empty(AdditiveSchemaGate.Inspect(
            "ALTER TABLE backwave.queue_limits ADD COLUMN paused boolean NOT NULL DEFAULT false;"));
        Assert.Empty(AdditiveSchemaGate.Inspect(
            "CREATE INDEX IF NOT EXISTS ix_x ON backwave.jobs (queue, due_time) WHERE state = 0;"));
        Assert.Empty(AdditiveSchemaGate.Inspect("CREATE TABLE backwave.workflows (workflow_id uuid PRIMARY KEY);"));
        // DROP INDEX is transparent to N-1 correctness — the documented allowed case (real v1→v2).
        Assert.Empty(AdditiveSchemaGate.Inspect("DROP INDEX IF EXISTS backwave.ix_backwave_jobs_leased;"));
    }

    private static string Excerpt(string statement)
    {
        var flat = string.Join(' ', statement.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length <= 160 ? flat : flat[..160] + "…";
    }
}
