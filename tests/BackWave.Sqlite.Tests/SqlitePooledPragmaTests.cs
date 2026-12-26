using BackWave.Core;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqlitePooledPragmaTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const int PoisonedConnections = 8;

    public static TheoryData<string, string> Pragmas => new()
    {
        { "PRAGMA query_only=1", "PRAGMA query_only" },
        { "PRAGMA reverse_unordered_selects=1", "PRAGMA reverse_unordered_selects" },
    };

    [Theory]
    [MemberData(nameof(Pragmas))]
    public async Task A_pragma_an_app_leaves_on_a_connection_built_with_the_stores_settings_does_not_reach_the_store(
        string pragma, string probe)
    {
        var expected = await RunLifecycleAsync(poison: null);

        var poisoned = await RunLifecycleAsync(poison: (pragma, probe));

        Assert.Equal(expected, poisoned);
    }

    private static async Task<IReadOnlyList<string>> RunLifecycleAsync((string Pragma, string Probe)? poison)
    {
        await using var temp = TempSqliteStore.Create();
        var store = temp.Store;
        if (poison is { } p)
        {
            await PoisonAppPoolAsync(AppConnectionString(temp.Path), p.Pragma, p.Probe);
        }

        var snapshot = new List<string>();
        Guid[] ids =
        [
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("00000000-0000-0000-0000-000000000003"),
        ];
        foreach (var (id, index) in ids.Select((id, index) => (id, index)))
        {
            var result = await store.EnqueueAsync(
                new NewJob(id, "pooled-pragma", "{}"u8.ToArray(), "pragma", T0.AddSeconds(index))
                {
                    Tags = JobTags.Empty.WithTag("Tenant", index % 2 == 0 ? "Acme" : "acme").WithTag("zone", $"z{index}"),
                },
                T0);
            snapshot.Add($"enqueue {id}: {result}");
        }

        var claimed = await store.ClaimAsync(new ClaimRequest("worker", ["pragma"], 10, TimeSpan.FromMinutes(5), T0.AddMinutes(1)));
        snapshot.Add("claimed " + string.Join(",", claimed.Select(job => $"{job.JobId}:{job.Attempt}:{Tags(job)}")));

        var outcomes = await store.ReportOutcomesAsync(
            claimed.Select(job => new OutcomeReport(job.JobId, "worker", job.Attempt, new JobOutcome.Success())).ToArray(),
            T0.AddMinutes(2));
        snapshot.Add("outcomes " + string.Join(",", outcomes.Select(o => $"{o.JobId}:{o.Result}")));

        var listed = await store.ListJobsAsync(new JobQuery { State = JobState.Succeeded });
        snapshot.Add("listed " + string.Join(",", listed.Select(job => $"{job.JobId}:{job.State}:{Tags(job)}")));

        var history = await store.GetJobHistoryAsync(ids[0]);
        snapshot.Add("history " + string.Join(",", history.Select(t => $"{t.State}:{t.Attempt}")));

        var suggestions = await store.SuggestTagsAsync(new TagSuggestQuery { Prefix = "ac" });
        snapshot.Add("suggest " + string.Join(",", suggestions.Select(s => $"{s.Key}={s.Value}")));

        var counts = await store.CountJobsAsync();
        snapshot.Add("counts " + string.Join(",", counts.Select(c => $"{c.Queue}:{c.State}:{c.Count}")));
        return snapshot;
    }

    private static string Tags(JobRecord job) => string.Join(";", job.Tags.Select(t => $"{t.Key}={t.Value}"));

    private static string AppConnectionString(string path) =>
        new SqliteConnectionStringBuilder($"Data Source={path}")
        {
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = 5,
        }.ConnectionString;

    private static async Task PoisonAppPoolAsync(string connectionString, string pragma, string probe)
    {
        var connections = new List<SqliteConnection>();
        try
        {
            for (var i = 0; i < PoisonedConnections; i++)
            {
                var connection = new SqliteConnection(connectionString);
                connections.Add(connection);
                await connection.OpenAsync();
                await using var set = connection.CreateCommand();
                set.CommandText = pragma;
                await set.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }

        await using var reopened = new SqliteConnection(connectionString);
        await reopened.OpenAsync();
        await using var read = reopened.CreateCommand();
        read.CommandText = probe;
        Assert.Equal(1L, await read.ExecuteScalarAsync());
    }
}
