using System.Text;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

// Scratch verifier probe for PR 181 (deleted after the run). Not part of the PR.
[Collection("oracle")]
public sealed class V181gLagProbe
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string MainText = """
        WITH cur AS (
            SELECT NVL((SELECT cursor_pos FROM backwave.observers WHERE observer_id = :id), -1) AS pos FROM dual
        )
        SELECT c.pos, agg.cnt, agg.oldest
        FROM cur c
        CROSS JOIN (
            SELECT COUNT(t.position) AS cnt, MIN(t.recorded_at) AS oldest
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            WHERE t.position > (SELECT pos FROM cur)
              AND t.state IN (0,1,2,3,4,5)
              AND (:wire IS NULL OR j.wire_name = :wire)
              AND (:queue IS NULL OR j.queue = :queue)
        ) agg
        """;

    private const string HeadText = """
        WITH cur AS (
            SELECT NVL((SELECT cursor_pos FROM backwave.observers WHERE NLSSORT(observer_id, 'NLS_SORT=BINARY') = NLSSORT(:id, 'NLS_SORT=BINARY')), -1) AS pos FROM dual
        )
        SELECT c.pos, agg.cnt, agg.oldest
        FROM cur c
        CROSS JOIN (
            SELECT COUNT(t.position) AS cnt, MIN(t.recorded_at) AS oldest
            FROM backwave.job_transitions t
            JOIN backwave.jobs j ON j.job_id = t.job_id
            WHERE t.position > (SELECT pos FROM cur)
              AND t.state IN (0,1,2,3,4,5)
              AND (:wire IS NULL OR j.wire_name = :wire COLLATE BINARY)
              AND (:queue IS NULL OR j.queue = :queue COLLATE BINARY)
        ) agg
        """;

    [Fact]
    public async Task Probe()
    {
        var output = new StringBuilder();
        void Log(string line) { output.AppendLine(line); Console.WriteLine("V181G " + line); }
        try
        {
            await RunAsync(Log);
        }
        finally
        {
            var path = Environment.GetEnvironmentVariable("V181G_OUT") ?? "/tmp/v181g-probe.txt";
            await File.WriteAllTextAsync(path, output.ToString());
        }
    }

    private static async Task RunAsync(Action<string> log)
    {
        await using (var sys = new OracleConnection(OracleTestDatabase.SystemConnectionString))
        {
            await sys.OpenAsync();
            await using var p = new OracleCommand(
                "SELECT name || '=' || value FROM v$parameter WHERE name IN ('compatible','max_string_size','optimizer_features_enable') ORDER BY name", sys);
            await using var r = await p.ExecuteReaderAsync();
            while (await r.ReadAsync()) log("param " + r.GetString(0));
            await using var v = new OracleCommand("SELECT banner_full FROM v$version", sys);
            log("version " + ((string)(await v.ExecuteScalarAsync())!).Replace('\n', ' '));
        }

        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        const int perVariant = 300;
        var seeds = new List<(string Queue, string Wire)>();
        for (var q = 0; q < 20; q++)
        {
            foreach (var variant in new[] { $"Orders-{q:00}", $"orders-{q:00}" })
            {
                for (var i = 0; i < perVariant; i++)
                {
                    seeds.Add((variant, i % 2 == 0 ? "Wire.A" : "wire.a"));
                }
            }
        }
        await Parallel.ForEachAsync(seeds, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (s, _) =>
        {
            var result = await store.EnqueueAsync(
                new NewJob(Guid.NewGuid(), s.Wire, "{}"u8.ToArray(), s.Queue, T0), T0);
            if (result != EnqueueResult.Ok) throw new InvalidOperationException(result.ToString());
        });

        var rows = new List<(long Position, string Wire, string Queue)>();
        await using (var c = await OracleTestDatabase.OpenAsync())
        {
            await using var read = new OracleCommand(
                "SELECT t.position, j.wire_name, j.queue FROM backwave.job_transitions t JOIN backwave.jobs j ON j.job_id = t.job_id", c);
            await using var r = await read.ExecuteReaderAsync();
            while (await r.ReadAsync()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        var maxPos = rows.Max(r => r.Position);
        var minPos = rows.Min(r => r.Position);
        log($"seeded jobs={seeds.Count} transitions={rows.Count} positions {minPos}..{maxPos}");

        var cursors = new (string Id, long? Cursor)[]
        {
            ("behind-norow", null),
            ("behind-0", 0),
            ("caught", maxPos - 10),
            ("caught-end", maxPos),
        };
        await using (var c = await OracleTestDatabase.OpenAsync())
        {
            foreach (var (id, cursor) in cursors.Where(x => x.Cursor is not null))
            {
                await using var ins = new OracleCommand("INSERT INTO backwave.observers (observer_id, cursor_pos) VALUES (:id, :pos)", c) { BindByName = true };
                ins.Parameters.Add("id", OracleDbType.Varchar2).Value = id;
                ins.Parameters.Add("pos", OracleDbType.Int64).Value = cursor!.Value;
                await ins.ExecuteNonQueryAsync();
            }
        }

        var filters = new (string Name, string? Wire, string? Queue)[]
        {
            ("none", null, null),
            ("w=Wire.A", "Wire.A", null),
            ("w=wire.a", "wire.a", null),
            ("w=WIRE.A(no job)", "WIRE.A", null),
            ("q=Orders-03", null, "Orders-03"),
            ("q=orders-03", null, "orders-03"),
            ("q=ORDERS-03(no job)", null, "ORDERS-03"),
            ("q=Empty(no job)", null, "Empty-Queue"),
            ("wq=Wire.A/Orders-03", "Wire.A", "Orders-03"),
            ("wq=wire.a/orders-03", "wire.a", "orders-03"),
            ("q=''", null, ""),
            ("wq=''/''", "", ""),
        };

        var binaryPool = PoolString();
        var ciPool = PoolString();
        await AlterAsync(binaryPool, "ALTER SESSION SET NLS_COMP = BINARY NLS_SORT = BINARY");
        await AlterAsync(ciPool, "ALTER SESSION SET NLS_COMP = LINGUISTIC NLS_SORT = BINARY_CI");
        log($"lane BINARY nls={await NlsAsync(binaryPool)}; lane CI nls={await NlsAsync(ciPool)}");
        foreach (var (lane, pool) in new[] { ("BINARY", binaryPool), ("CI", ciPool) })
        {
            await using var c = new OracleConnection(pool);
            await c.OpenAsync();
            await using var bare = new OracleCommand("SELECT COUNT(*) FROM dual WHERE 'Wire.A' = :x", c);
            bare.Parameters.Add("x", OracleDbType.Varchar2).Value = "WIRE.A";
            await using var collated = new OracleCommand("SELECT COUNT(*) FROM dual WHERE 'Wire.A' = :x COLLATE BINARY", c);
            collated.Parameters.Add("x", OracleDbType.Varchar2).Value = "WIRE.A";
            log($"sanity {lane}: bare '=' match={await bare.ExecuteScalarAsync()} COLLATE BINARY match={await collated.ExecuteScalarAsync()}");
        }

        var totals = new Dictionary<string, (int Cases, int HeadMore, int HeadLess, long MainSum, long HeadSum, int Wrong, int StoreMismatch)>();
        foreach (var phase in new[] { "nostats", "hist" })
        {
            if (phase == "hist")
            {
                await using var c = await OracleTestDatabase.OpenAsync();
                await using var g = new OracleCommand(
                    "BEGIN DBMS_STATS.GATHER_SCHEMA_STATS(ownname => USER, method_opt => 'FOR ALL COLUMNS SIZE 254', no_invalidate => FALSE); END;", c);
                await g.ExecuteNonQueryAsync();
                log("gathered schema stats with histograms (SIZE 254)");
            }
            foreach (var order in new[] { "A", "B" })
            {
                foreach (var (lane, pool) in new[] { ("BINARY", binaryPool), ("CI", ciPool) })
                {
                    var headStore = new OracleJobStore(new OracleStoreOptions { ConnectionString = pool });
                    var key = $"{phase}/{order}/{lane}";
                    var t = (Cases: 0, HeadMore: 0, HeadLess: 0, MainSum: 0L, HeadSum: 0L, Wrong: 0, StoreMismatch: 0);
                    log($"--- {key}: case | main reads | head reads | head pending | expected (binary) | main pending");
                    foreach (var (id, cursor) in cursors)
                    {
                        foreach (var (name, wire, queue) in filters)
                        {
                            (long Reads, Lag Value) m = default, h = default;
                            for (var call = 0; call < 3; call++)
                            {
                                if (order == "A")
                                {
                                    m = await MeasureAsync(pool, MainText, id, wire, queue);
                                    h = await MeasureAsync(pool, HeadText, id, wire, queue);
                                }
                                else
                                {
                                    h = await MeasureAsync(pool, HeadText, id, wire, queue);
                                    m = await MeasureAsync(pool, MainText, id, wire, queue);
                                }
                            }
                            var cur = cursor ?? -1;
                            var w = string.IsNullOrEmpty(wire) ? null : wire;
                            var q = string.IsNullOrEmpty(queue) ? null : queue;
                            var expected = rows.Count(r => r.Position > cur
                                && (w is null || string.Equals(r.Wire, w, StringComparison.Ordinal))
                                && (q is null || string.Equals(r.Queue, q, StringComparison.Ordinal)));
                            var viaStore = await headStore.GetObserverLagAsync(
                                new ObserverLagRequest(id, Enum.GetValues<JobState>(), wire, queue));
                            var wrong = h.Value.Pending != expected || h.Value.Cursor != cur;
                            var storeMismatch = viaStore.Pending != h.Value.Pending || viaStore.Cursor != h.Value.Cursor
                                || (viaStore.OldestPendingAt is null) != (h.Value.Oldest is null);
                            t.Cases++;
                            t.MainSum += m.Reads;
                            t.HeadSum += h.Reads;
                            if (h.Reads > m.Reads * 1.01 + 2) t.HeadMore++;
                            if (m.Reads > h.Reads * 1.01 + 2) t.HeadLess++;
                            if (wrong) t.Wrong++;
                            if (storeMismatch) t.StoreMismatch++;
                            log($"{id}/{name} | {m.Reads} | {h.Reads} | {h.Value.Pending} | {expected} | {m.Value.Pending}"
                                + (wrong ? " | HEAD-WRONG" : "") + (storeMismatch ? " | STORE-MISMATCH" : ""));
                        }
                    }
                    totals[key] = t;
                }
            }
        }

        log("=== summary: lane | cases | head reads more | head reads less | main sum | head sum | head wrong | store!=raw");
        foreach (var (k, t) in totals)
        {
            log($"{k} | {t.Cases} | {t.HeadMore} | {t.HeadLess} | {t.MainSum} | {t.HeadSum} | {t.Wrong} | {t.StoreMismatch}");
        }
        await using (var c = new OracleConnection(OracleTestDatabase.SystemConnectionString))
        {
            await c.OpenAsync();
            await using var plans = new OracleCommand(
                "SELECT CASE WHEN sql_text LIKE '%COLLATE BINARY%' THEN 'head' ELSE 'main' END || ' child=' || child_number || ' plan=' || plan_hash_value || ' execs=' || executions || ' gets=' || buffer_gets || ' bind_aware=' || is_bind_aware "
                + "FROM v$sql WHERE sql_text LIKE 'WITH cur AS (%' AND sql_text LIKE '%t.state IN (0,1,2,3,4,5)%' ORDER BY 1", c);
            try
            {
                await using var r = await plans.ExecuteReaderAsync();
                while (await r.ReadAsync()) log("plan " + r.GetString(0));
            }
            catch (OracleException e)
            {
                log("plan query failed: " + e.Message);
            }
        }
    }

    private readonly record struct Lag(long Cursor, int Pending, DateTimeOffset? Oldest);

    private static async Task<(long Reads, Lag Value)> MeasureAsync(string pool, string sql, string id, string? wire, string? queue)
    {
        await using var c = new OracleConnection(pool);
        await c.OpenAsync();
        var before = await ReadsAsync(c);
        var calib = await ReadsAsync(c) - before;
        var start = await ReadsAsync(c);
        await using var cmd = new OracleCommand(sql, c) { BindByName = true };
        cmd.Parameters.Add(new OracleParameter("id", OracleDbType.Varchar2) { Value = id });
        cmd.Parameters.Add(new OracleParameter("wire", OracleDbType.Varchar2) { Value = (object?)wire ?? DBNull.Value });
        cmd.Parameters.Add(new OracleParameter("queue", OracleDbType.Varchar2) { Value = (object?)queue ?? DBNull.Value });
        Lag value;
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            await r.ReadAsync();
            value = new Lag(r.GetInt64(0), (int)r.GetInt64(1), r.IsDBNull(2) ? null : T0);
        }
        var end = await ReadsAsync(c);
        return (end - start - calib, value);
    }

    private static async Task<long> ReadsAsync(OracleConnection c)
    {
        await using var s = new OracleCommand(
            "SELECT m.value FROM v$mystat m JOIN v$statname n ON n.statistic# = m.statistic# WHERE n.name = 'session logical reads'", c);
        return Convert.ToInt64(await s.ExecuteScalarAsync());
    }

    private static string PoolString() => new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
    {
        MinPoolSize = 0,
        MaxPoolSize = 1,
        ConnectionLifeTime = 900_000 + Random.Shared.Next(1, 90_000),
    }.ConnectionString;

    private static async Task AlterAsync(string pool, string sql)
    {
        await using var c = new OracleConnection(pool);
        await c.OpenAsync();
        await using var a = new OracleCommand(sql, c);
        await a.ExecuteNonQueryAsync();
    }

    private static async Task<string> NlsAsync(string pool)
    {
        await using var c = new OracleConnection(pool);
        await c.OpenAsync();
        await using var read = new OracleCommand(
            "SELECT LISTAGG(value, '/') WITHIN GROUP (ORDER BY parameter) FROM nls_session_parameters WHERE parameter IN ('NLS_COMP', 'NLS_SORT')", c);
        return (string)(await read.ExecuteScalarAsync())!;
    }
}
