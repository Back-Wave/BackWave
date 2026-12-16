using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The v7 to v8 upgrade in place and the shape of the Agents tables: a schema the v7 scripts built, with a
/// workflow in it, takes the Agents tables and keeps its rows, a second run of the script changes nothing, a
/// custom schema holds every Agents object the default one does, and every text key compares ordinally.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerAgentsMigrationTests : IAsyncLifetime
{
    private const string Schema = "bw_v8mig";

    private static readonly string[] AgentsTables =
    [
        "agent_audit", "agent_audit_approvals", "agent_audit_exporters", "agent_audit_holds", "agent_audit_horizon",
        "agent_audit_run_attributes", "agent_budget_reservation_lines", "agent_budget_reservations", "agent_budgets",
        "agent_control_epoch", "agent_controls", "agent_holds", "agent_inboxes", "agent_run_attributes",
        "agent_run_continuations", "agent_signals", "agent_taken_keys", "agent_timeouts", "state_blobs",
    ];

    [Fact]
    public async Task AV7Schema_MigratesInPlaceToV8_AndARerunChangesNothing()
    {
        await ApplyScriptsThroughAsync(version: 7);
        Assert.Equal(7, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
        var workflowId = Guid.NewGuid();
        await ExecuteAsync(
            $"INSERT INTO {Schema}.workflows (workflow_id, created_at) VALUES ('{workflowId}', SYSDATETIMEOFFSET())");

        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);

        Assert.Equal(8, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.workflows"));
        Assert.Equal(0, await ScalarAsync($"SELECT epoch FROM {Schema}.agent_control_epoch WHERE id = 1"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.agent_audit_horizon WHERE id = 1 AND epoch = 0 AND candidate_pos IS NULL AND horizon_pos = 0"));
        await ExecuteAsync(
            $"INSERT INTO {Schema}.state_blobs (workflow_id, address, content) VALUES ('{workflowId}', 0x{new string('A', 64)}, 0x01)");

        var before = await ObjectsAsync(Schema);
        await ApplyScriptAsync("0008_agents.sql");

        Assert.Equal(before, await ObjectsAsync(Schema));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.schema_version"));
        Assert.Equal(8, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.agent_control_epoch"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.agent_audit_horizon"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.state_blobs"));
    }

    // A v8 node that runs its scripts on a database a later version stamped must not stamp the version back.
    [Fact]
    public async Task TheV8Script_NeverStampsALaterVersionBackDown()
    {
        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);
        await ExecuteAsync($"UPDATE {Schema}.schema_version SET version = 9");

        await ApplyScriptAsync("0008_agents.sql");

        Assert.Equal(9, await ScalarAsync($"SELECT version FROM {Schema}.schema_version"));
    }

    // Every Agents table, its columns, its indexes with their filters, and the audit sequence are the same under a
    // custom schema as under the default one, and no index or constraint name carries the schema name.
    [Fact]
    public async Task ACustomSchema_HoldsEveryAgentsObjectTheDefaultSchemaHolds()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);

        var custom = await AgentsShapeAsync(Schema);
        Assert.Equal(await AgentsShapeAsync("backwave"), custom);
        Assert.Equal(AgentsTables, custom.Where(row => row.StartsWith("table ", StringComparison.Ordinal))
            .Select(row => row.Split(' ')[1]).Distinct().Order(StringComparer.Ordinal));
        Assert.Contains("sequence agent_audit_sequence", custom);
        Assert.DoesNotContain(custom, row => row.Contains("backwave", StringComparison.Ordinal));
        Assert.DoesNotContain(custom, row => row.Contains(Schema, StringComparison.Ordinal));
    }

    // tenant=Acme and tenant=acme are two scopes: every bounded text column of the Agents tables compares by code
    // point, and every key that holds a scope or a key the caller names keeps both spellings apart.
    [Fact]
    public async Task EveryAgentsTextKey_TellsTenantAcmeFromTenantAcmeInLowerCase()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        Assert.Equal([], await TextColumnsNotBin2Async());

        var workflowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await ExecuteAsync(
            $"""
             INSERT INTO backwave.workflows (workflow_id, created_at) VALUES ('{workflowId}', SYSDATETIMEOFFSET());
             INSERT INTO backwave.agent_run_attributes ([key], [value], workflow_id) VALUES
                 (N'tenant', N'Acme', '{workflowId}'), (N'tenant', N'acme', '{workflowId}'),
                 (N'Tenant', N'acme', '{workflowId}');
             INSERT INTO backwave.agent_audit_run_attributes (run_id, [key], [value]) VALUES
                 ('{runId}', N'tenant', N'Acme'), ('{runId}', N'tenant', N'acme'), ('{runId}', N'Tenant', N'acme');
             INSERT INTO backwave.agent_signals (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, received_at)
             VALUES ('{workflowId}', '{runId}', NEWID(), N'tenant=Acme', N'tenant=Acme', 0x00, 0x00, 0),
                    ('{workflowId}', '{runId}', NEWID(), N'tenant=acme', N'tenant=acme', 0x00, 0x00, 0);
             INSERT INTO backwave.agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash) VALUES
                 ('{runId}', N'tenant=Acme', N'w', 0x00), ('{runId}', N'tenant=acme', N'w', 0x00);
             INSERT INTO backwave.agent_budgets (budget_key, mode, unit, consumed) VALUES
                 ('tenant=Acme', 0, 'tokens', 0), ('tenant=acme', 0, 'tokens', 0);
             INSERT INTO backwave.agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry) VALUES
                 (N'tenant=Acme', 0, N'w', 0), (N'tenant=acme', 0, N'w', 0);
             INSERT INTO backwave.agent_controls (control_id, scope_kind, scope_key, scope_value, verb, actor, reason, created_at, epoch)
             VALUES (NEWID(), 1, N'tenant', N'Acme', 0, N'op', N'r', 0, 1), (NEWID(), 1, N'tenant', N'acme', 0, N'op', N'r', 0, 1);
             INSERT INTO backwave.agent_audit_holds (hold_id, scope_kind, scope_key, scope_value, actor, reason, placed_at)
             VALUES (NEWID(), 0, N'tenant', N'Acme', N'op', N'r', 0), (NEWID(), 0, N'tenant', N'acme', N'op', N'r', 0);
             """);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_run_attributes WHERE [key] = N'tenant' AND [value] = N'acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_audit_run_attributes WHERE [key] = N'tenant' AND [value] = N'acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_signals WHERE dedupe_key = N'tenant=acme' AND wait_key = N'tenant=acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_taken_keys WHERE dedupe_key = N'tenant=acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_budgets WHERE budget_key = 'tenant=acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_audit_exporters WHERE exporter_id = N'tenant=acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_controls WHERE scope_key = N'tenant' AND scope_value = N'acme'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM backwave.agent_audit_holds WHERE scope_key = N'tenant' AND scope_value = N'acme'"));
    }

    // 'a' and 'a ' are two keys. SQL Server pads trailing spaces in every string comparison, also under BIN2, so a
    // primary key or a unique index on the text alone would refuse the second row with 2627 or 2601.
    [Fact]
    public async Task EveryCallerChosenTextKey_TellsATrailingSpaceApart()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO backwave.workflows (workflow_id, created_at) VALUES ('{workflowId}', SYSDATETIMEOFFSET())");
        (string Table, string Insert)[] inserts =
        [
            ("agent_run_attributes",
                "INSERT INTO backwave.agent_run_attributes ([key], [value], workflow_id) VALUES " +
                $"(N'tenant', N'acme', '{workflowId}'), (N'tenant', N'acme ', '{workflowId}'), (N'tenant ', N'acme', '{workflowId}')"),
            ("agent_signals",
                "INSERT INTO backwave.agent_signals (workflow_id, run_id, signal_id, wait_key, dedupe_key, payload_hash, payload, received_at) " +
                $"VALUES ('{workflowId}', '{runId}', NEWID(), N'w', N'd', 0x00, 0x00, 0), ('{workflowId}', '{runId}', NEWID(), N'w', N'd ', 0x00, 0x00, 0)"),
            ("agent_taken_keys",
                "INSERT INTO backwave.agent_taken_keys (run_id, dedupe_key, wait_key, payload_hash) VALUES " +
                $"('{runId}', N'd', N'w', 0x00), ('{runId}', N'd ', N'w', 0x00)"),
            ("agent_audit_run_attributes",
                "INSERT INTO backwave.agent_audit_run_attributes (run_id, [key], [value]) VALUES " +
                $"('{runId}', N'tenant', N'acme'), ('{runId}', N'tenant', N'acme '), ('{runId}', N'tenant ', N'acme')"),
            ("agent_audit_exporters",
                "INSERT INTO backwave.agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry) VALUES " +
                "(N'e', 0, N'w', 0), (N'e ', 0, N'w', 0)"),
        ];

        var refused = new List<string>();
        foreach (var (table, insert) in inserts)
        {
            try
            {
                await ExecuteAsync(insert);
            }
            catch (SqlException exception) when (exception.Number is 2627 or 2601)
            {
                refused.Add($"{table}: {exception.Message}");
            }
        }

        Assert.Empty(refused);
        Assert.Equal([], await UniqueTextKeysWithoutTheirLengthAsync());
    }

    // Every text column in a primary key or a unique index of the Agents tables, named with its table and its index,
    // that the next column of that key does not follow with its length in bytes, <column>_bytes. A budget key is
    // visible ASCII, so it holds no space and needs none.
    private static async Task<List<string>> UniqueTextKeysWithoutTheirLengthAsync()
    {
        var columns = new List<string>();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT t.name + '.' + c.name + ' in ' + i.name
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_unique = 1
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.schema_id = SCHEMA_ID('backwave')
              AND (t.name LIKE 'agent[_]%' OR t.name = 'state_blobs')
              AND ty.name IN ('char', 'varchar', 'nchar', 'nvarchar')
              AND c.name <> 'budget_key'
              AND NOT EXISTS (
                  SELECT 1 FROM sys.index_columns next
                  JOIN sys.columns nc ON nc.object_id = next.object_id AND nc.column_id = next.column_id
                  JOIN sys.computed_columns cc ON cc.object_id = nc.object_id AND cc.column_id = nc.column_id
                  WHERE next.object_id = ic.object_id AND next.index_id = ic.index_id
                    AND next.key_ordinal = ic.key_ordinal + 1
                    AND nc.name = c.name + '_bytes' AND cc.is_persisted = 1 AND nc.is_nullable = 0
                    AND cc.definition = '(datalength([' + c.name + ']))')
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }
        return columns;
    }

    // The text columns of the Agents tables that are bounded, so a key or a compared value, with any collation but
    // the ordinal one.
    private static async Task<List<string>> TextColumnsNotBin2Async()
    {
        var columns = new List<string>();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT t.name + '.' + c.name + ' ' + ISNULL(c.collation_name, 'none')
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.schema_id = SCHEMA_ID('backwave')
              AND (t.name LIKE 'agent[_]%' OR t.name = 'state_blobs')
              AND ty.name IN ('char', 'varchar', 'nchar', 'nvarchar')
              AND c.max_length <> -1
              AND ISNULL(c.collation_name, '') <> 'Latin1_General_100_BIN2'
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }
        return columns;
    }

    // Every table, column, index, and sequence of the Agents objects in one schema, by name and definition.
    private static async Task<List<string>> AgentsShapeAsync(string schema)
    {
        var rows = new List<string>();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT 'table', t.name, c.name, ty.name COLLATE DATABASE_DEFAULT, CAST(c.max_length AS varchar(10)), c.collation_name COLLATE DATABASE_DEFAULT,
                   CAST(c.is_nullable AS varchar(1)), CAST(c.is_identity AS varchar(1)), cc.definition COLLATE DATABASE_DEFAULT, d.definition COLLATE DATABASE_DEFAULT
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.default_constraints d ON d.parent_object_id = c.object_id AND d.parent_column_id = c.column_id
            WHERE t.schema_id = SCHEMA_ID(@schema) AND (t.name LIKE 'agent[_]%' OR t.name = 'state_blobs')
            UNION ALL
            SELECT 'index', t.name,
                   CASE WHEN i.is_primary_key = 1 THEN 'pk' WHEN i.is_unique_constraint = 1 THEN 'uq' ELSE i.name END,
                   i.type_desc COLLATE DATABASE_DEFAULT, CAST(i.is_unique AS varchar(1)), i.filter_definition COLLATE DATABASE_DEFAULT,
                   STRING_AGG(c.name + CASE WHEN ic.is_included_column = 1 THEN '+' ELSE '' END, ',')
                       WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, c.name),
                   NULL, NULL, NULL
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE t.schema_id = SCHEMA_ID(@schema) AND (t.name LIKE 'agent[_]%' OR t.name = 'state_blobs')
            GROUP BY t.name, i.name, i.is_primary_key, i.is_unique_constraint, i.type_desc, i.is_unique, i.filter_definition
            UNION ALL
            SELECT 'foreign key', OBJECT_NAME(f.parent_object_id), OBJECT_NAME(f.referenced_object_id),
                   f.delete_referential_action_desc COLLATE DATABASE_DEFAULT, NULL, NULL, NULL, NULL, NULL, NULL
            FROM sys.foreign_keys f
            WHERE f.schema_id = SCHEMA_ID(@schema)
            UNION ALL
            SELECT 'sequence', s.name, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM sys.sequences s WHERE s.schema_id = SCHEMA_ID(@schema) AND s.name LIKE 'agent[_]%'
            """,
            connection);
        command.Parameters.AddWithValue("schema", schema);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var parts = Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : reader.GetString(i));
            rows.Add(string.Join(' ', parts).TrimEnd().Replace($"[{schema}]", "[schema]", StringComparison.Ordinal));
        }
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    // Every object of the schema with the instant it last changed, and every index by name.
    private static async Task<List<string>> ObjectsAsync(string schema)
    {
        var objects = new List<string>();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT o.type, o.name, CONVERT(varchar(30), o.modify_date, 126)
            FROM sys.objects o WHERE o.schema_id = SCHEMA_ID(@schema)
            UNION ALL
            SELECT 'index', OBJECT_NAME(i.object_id), i.name
            FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id
            WHERE o.schema_id = SCHEMA_ID(@schema) AND i.name IS NOT NULL
            """,
            connection);
        command.Parameters.AddWithValue("schema", schema);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add($"{reader.GetString(0).Trim()} {reader.GetString(1)} {reader.GetString(2)}");
        }
        objects.Sort(StringComparer.Ordinal);
        return objects;
    }

    private static async Task ApplyScriptsThroughAsync(int version)
    {
        var scripts = typeof(SqlServerMigrator).Assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Take(version);
        foreach (var script in scripts)
        {
            await ApplyScriptAsync(script);
        }
    }

    // Runs one shipped schema script, rewritten into this class's schema, exactly as the migrator would.
    private static async Task ApplyScriptAsync(string fileName)
    {
        var assembly = typeof(SqlServerMigrator).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(name => name.EndsWith(fileName, StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        await ExecuteAsync(new SchemaRewriter(Schema).Rewrite(await reader.ReadToEndAsync()));
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public Task InitializeAsync() => SqlServerTestDatabase.DropSchemaAsync(Schema);

    public Task DisposeAsync() => SqlServerTestDatabase.DropSchemaAsync(Schema);
}
