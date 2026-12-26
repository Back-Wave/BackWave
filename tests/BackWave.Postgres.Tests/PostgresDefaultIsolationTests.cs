using System.Collections.Concurrent;
using System.Data;
using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

[Collection("postgres")]
public sealed class PostgresDefaultIsolationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string RaisedRole = "backwave_raised_isolation";
    private const int Jobs = 400;
    private const int Claimers = 8;

    [Theory]
    [InlineData("options", "repeatable read")]
    [InlineData("options", "serializable")]
    [InlineData("role", "repeatable read")]
    [InlineData("role", "serializable")]
    public async Task Contended_claims_lease_every_job_once_under_a_raised_default_isolation(string source, string level)
    {
        await using var seed = await PostgresTestDatabase.CreateFreshStoreAsync();
        var queue = $"raised-{Guid.NewGuid():N}";
        var jobIds = new HashSet<Guid>();
        for (var i = 0; i < Jobs; i++)
        {
            var job = new NewJob(Guid.NewGuid(), "raised-isolation", "{}"u8.ToArray(), queue, T0);
            Assert.Equal(EnqueueResult.Ok, await seed.EnqueueAsync(job, T0));
            jobIds.Add(job.JobId);
        }
        var connectionString = source == "options"
            ? OptionsConnectionString(level)
            : await RoleConnectionStringAsync(level);
        await AssertTheDefaultIsRaisedAsync(connectionString, level);

        await using var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = Claimers + 2 }.ConnectionString,
        });
        var leased = new ConcurrentBag<Guid>();
        var faults = new ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, Claimers).Select(worker => Task.Run(async () =>
        {
            while (true)
            {
                IReadOnlyList<JobRecord> claimed;
                try
                {
                    claimed = await store.ClaimAsync(new ClaimRequest($"w{worker}", [queue], 4, TimeSpan.FromMinutes(5), T0));
                }
                catch (PostgresException exception)
                {
                    faults.Add($"{exception.SqlState} {exception.MessageText}");
                    continue;
                }
                if (claimed.Count == 0)
                {
                    return;
                }
                foreach (var job in claimed)
                {
                    leased.Add(job.JobId);
                }
            }
        })));

        Assert.Empty(faults.Distinct());
        Assert.Equal(Jobs, leased.Count);
        Assert.Equal(jobIds, leased.ToHashSet());
    }

    [Fact]
    public async Task Concurrent_one_statement_enqueues_all_land_under_a_serializable_default()
    {
        await using var seed = await PostgresTestDatabase.CreateFreshStoreAsync();
        var queue = $"raised-{Guid.NewGuid():N}";
        await using var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(OptionsConnectionString("serializable"))
            {
                MaxPoolSize = Claimers + 2,
            }.ConnectionString,
        });
        var faults = new ConcurrentBag<string>();
        var enqueued = new ConcurrentBag<Guid>();
        await Task.WhenAll(Enumerable.Range(0, Claimers).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < Jobs / Claimers; i++)
            {
                try
                {
                    var job = new NewJob(Guid.NewGuid(), "raised-isolation", "{}"u8.ToArray(), queue, T0);
                    Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
                    enqueued.Add(job.JobId);
                }
                catch (PostgresException exception)
                {
                    faults.Add($"{exception.SqlState} {exception.MessageText}");
                }
            }
        })));

        Assert.Empty(faults.Distinct());
        Assert.Equal(Jobs, enqueued.Count);
        foreach (var jobId in enqueued)
        {
            Assert.NotNull(await seed.GetJobAsync(jobId));
        }
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead, "repeatable read")]
    [InlineData(IsolationLevel.Serializable, "serializable")]
    public async Task A_transactional_enqueue_keeps_the_callers_isolation_level(IsolationLevel callerLevel, string expected)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var job = new NewJob(Guid.NewGuid(), "raised-isolation", "{}"u8.ToArray(), $"caller-{Guid.NewGuid():N}", T0);
        await using var caller = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await caller.OpenAsync();
        await using var transaction = await caller.BeginTransactionAsync(callerLevel);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM backwave.jobs", caller, transaction))
        {
            await read.ExecuteScalarAsync();
        }

        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0, transaction));

        await using (var level = new NpgsqlCommand("SHOW transaction_isolation", caller, transaction))
        {
            Assert.Equal(expected, await level.ExecuteScalarAsync());
        }
        await transaction.CommitAsync();
        Assert.NotNull(await store.GetJobAsync(job.JobId));
    }

    [Fact]
    public async Task A_governance_hold_placed_and_released_in_a_repeatable_read_transaction_keeps_its_level()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var hold = new GovernanceHold
        {
            HoldId = Guid.NewGuid(),
            Scope = new GovernanceHoldScope.Runs(new RunAttribute("tenant", $"acme-{Guid.NewGuid():N}")),
            Actor = "alice",
            Reason = "investigation",
        };
        await using var caller = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await caller.OpenAsync();
        await using var transaction = PostgresTestDatabase.BeginRepeatableReadPastItsFirstSnapshot(caller);

        Assert.Equal(GovernanceHoldPlaceResult.Placed, await store.PlaceGovernanceHoldAsync(hold, T0, transaction));
        Assert.Equal(
            GovernanceHoldReleaseResult.Released,
            await store.ReleaseGovernanceHoldAsync(hold.HoldId, "bob", T0.AddDays(1), transaction));

        await using (var level = new NpgsqlCommand("SHOW transaction_isolation", caller, transaction))
        {
            Assert.Equal("repeatable read", await level.ExecuteScalarAsync());
        }
        await transaction.CommitAsync();
        Assert.Equal("bob", (await store.GetGovernanceHoldAsync(hold.HoldId))!.ReleasedBy);
    }

    private static string OptionsConnectionString(string level) => new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString)
    {
        Options = $"-c default_transaction_isolation={level.Replace(" ", "\\ ", StringComparison.Ordinal)}",
    }.ConnectionString;

    private static async Task<string> RoleConnectionStringAsync(string level)
    {
        await using var admin = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await admin.OpenAsync();
        await using var setup = new NpgsqlCommand($"""
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{RaisedRole}') THEN
                    CREATE ROLE {RaisedRole} LOGIN NOSUPERUSER PASSWORD '{RaisedRole}';
                END IF;
            END $$;
            GRANT USAGE ON SCHEMA backwave TO {RaisedRole};
            GRANT ALL ON ALL TABLES IN SCHEMA backwave TO {RaisedRole};
            GRANT ALL ON ALL SEQUENCES IN SCHEMA backwave TO {RaisedRole};
            ALTER ROLE {RaisedRole} SET default_transaction_isolation = '{level}';
            """, admin);
        await setup.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString)
        {
            Username = RaisedRole,
            Password = RaisedRole,
        }.ConnectionString;
    }

    private static async Task AssertTheDefaultIsRaisedAsync(string connectionString, string level)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var show = new NpgsqlCommand("SHOW transaction_isolation", connection);
        Assert.True(
            level == (string?)await show.ExecuteScalarAsync(),
            $"Precondition: a statement outside a transaction runs at the raised default, {level}.");
    }
}
