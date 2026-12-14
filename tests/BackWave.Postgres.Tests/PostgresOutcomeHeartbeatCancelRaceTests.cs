using BackWave.Core;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The outcome batch locks its rows in one statement and writes them in the next. A row whose lease had
/// lapsed at the lock statement can still pass the fence at the write, when the same worker's heartbeat,
/// stamped with an earlier instant, renews it in between. A cancel that commits while the write runs must
/// still end that row Cancelled, not leave it Scheduled with the cancel pending.
/// </summary>
[Collection("postgres")]
public sealed class PostgresOutcomeHeartbeatCancelRaceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(10);
    private const string Reporter = "outcome-heartbeat-cancel-race";

    // The held row sorts first, so the batch waits on it before it reaches the renewed row.
    private static readonly Guid Held = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Renewed = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task A_cancel_on_a_row_renewed_between_the_lock_and_the_write_is_not_lost()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Reporter);
        await using var worker = await PostgresTestDatabase.CreateFreshStoreAsync();
        foreach (var id in new[] { Held, Renewed })
        {
            await store.EnqueueAsync(new NewJob(id, "race", "{}"u8.ToArray(), "race", T0), T0);
        }
        var claimed = await store.ClaimAsync(new ClaimRequest("w1", ["race"], 2, Lease, T0));
        Assert.Equal(2, claimed.Count);
        Assert.True(Assert.Single(await worker.HeartbeatAsync("w1", [Held], Lease, T0.AddSeconds(5))).Renewed);

        // At the batch's instant the held row is live and the other row's lease has just lapsed.
        var now = T0 + Lease;
        await using var holder = await OpenAsync();
        await ExecuteAsync(holder, $"BEGIN; SELECT 1 FROM backwave.jobs WHERE job_id = '{Held}' FOR UPDATE");
        var report = Task.Run(async () => await store.ReportOutcomesAsync(
            [.. claimed.Select(job => new OutcomeReport(
                job.JobId, "w1", job.Attempt, new JobOutcome.Failure(now.AddSeconds(10), "boom")))],
            now));
        await WaitUntilBlockedByAsync(holder);

        // The same worker's heartbeat, stamped before the lease lapsed, renews the row.
        Assert.True(Assert.Single(await worker.HeartbeatAsync("w1", [Renewed], Lease, now.AddSeconds(-1))).Renewed);

        // An operator cancel takes the row lock and sets the flag, as CancelJobAsync does, and commits
        // only once the batch waits on it.
        await using var canceller = await OpenAsync();
        await ExecuteAsync(canceller, $"""
            BEGIN;
            SELECT state, attempt FROM backwave.jobs WHERE job_id = '{Renewed}' FOR UPDATE;
            UPDATE backwave.jobs SET cancel_requested = true WHERE job_id = '{Renewed}'
            """);
        await ExecuteAsync(holder, "ROLLBACK");
        await WaitUntilBlockedByAsync(canceller);
        await ExecuteAsync(canceller, "COMMIT");

        await report;
        var job = (await store.GetJobAsync(Renewed))!;
        Assert.False(
            job.State == JobState.Scheduled && job.CancelRequested,
            "The batch wrote a retry over the pending cancel, so the cancelled job runs again.");
        Assert.Equal(JobState.Cancelled, job.State);
    }

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitUntilBlockedByAsync(NpgsqlConnection blocker)
    {
        await using var connection = await OpenAsync();
        await using var blocked = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND application_name = @app AND @blocker = ANY(pg_blocking_pids(pid))
            """, connection);
        blocked.Parameters.AddWithValue("app", Reporter);
        blocked.Parameters.AddWithValue("blocker", blocker.ProcessID);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if ((long)(await blocked.ExecuteScalarAsync())! > 0)
            {
                return;
            }
            await Task.Delay(25);
        }
        Assert.Fail($"The outcome batch never waited on backend {blocker.ProcessID}.");
    }
}
