using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BackWave.SqlServer.Tests;

public sealed record ConnectionLossJob(string Name);

public sealed class ConnectionLossHandler : IJobHandler<ConnectionLossJob>
{
    public Task HandleAsync(ConnectionLossJob job, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[JsonSerializable(typeof(ConnectionLossJob))]
internal sealed partial class ConnectionLossJsonContext : JsonSerializerContext;

/// <summary>
/// A worker group on SQL Server must ride out a lost connection: the group degrades, retries on the next poll,
/// and runs the job once the database answers. SqlClient leaves IsTransient false on every SqlException, so the
/// store classifies these faults itself. Each store runs under its own application name, so a test kills only
/// the sessions of its own store.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerConnectionLossTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Group = "connection-loss-workers";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private const int ConnectTimeoutSeconds = 3;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Another session kills the claim's session while it sits between two statements with its transaction
    // open, as a KILL or a failover does. The claim's next statement finds the connection dead.
    [Fact]
    public async Task A_store_session_killed_between_two_statements_degrades_the_group_and_its_job_runs_on_a_later_poll()
    {
        var observer = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var application = ApplicationName();
        var killed = 0;
        var degradedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = Named(SqlServerTestDatabase.ConnectionString, application),
            FaultHook = async (name, cancellationToken) =>
            {
                if (name != "claim")
                {
                    return;
                }
                if (Volatile.Read(ref killed) == 0)
                {
                    Volatile.Write(ref killed, await KillAsync(application, "open_transaction_count > 0"));
                }
                else
                {
                    // The retry's success clears the degraded mark, so it waits until the test has seen the mark.
                    await degradedSeen.Task.WaitAsync(cancellationToken);
                }
            },
        });
        var jobId = await EnqueueAsync(observer);

        using var host = BuildHost(store);
        var health = host.Services.GetRequiredService<BackWaveHealth>();
        await host.StartAsync();
        try
        {
            var cause = await WaitForDegradedAsync(health, "the killed session to mark the group degraded");
            output.WriteLine($"killed {Volatile.Read(ref killed)} session(s); degraded: {cause}");
            degradedSeen.SetResult();
            await WaitForSucceededAsync(observer, health, jobId, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // The KILL lands while the claim's statement runs: the statement waits on a row lock that another session
    // holds, so the kill finds it running.
    [Fact]
    public async Task A_store_session_killed_while_its_statement_runs_degrades_the_group_and_its_job_runs_on_a_later_poll()
    {
        var observer = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var application = ApplicationName();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = Named(SqlServerTestDatabase.ConnectionString, application),
        });
        var jobId = await EnqueueAsync(observer);
        await using var rival = await SqlServerTestDatabase.OpenAsync();
        await using var holding = await BlockClaimsAsync(rival);

        using var host = BuildHost(store);
        var health = host.Services.GetRequiredService<BackWaveHealth>();
        await host.StartAsync();
        try
        {
            await WaitForBlockedAsync(application, rival, health);
            Assert.Equal(1, await KillAsync(application, BlockedBy(rival)));
            var cause = await WaitForDegradedAsync(health, "the killed statement to mark the group degraded");
            output.WriteLine($"degraded: {cause}");

            await holding.RollbackAsync();
            await WaitForSucceededAsync(observer, health, jobId, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // A failover as the store sees it: the network drops while the claim holds its transaction open between two
    // statements, and connects are refused until the database answers again on the same address. The store
    // reaches the database only through a loopback forwarder, so the test can cut it.
    // A drop that SqlClient sees on an asynchronous read or write, as while a statement waits on the server, is
    // left out here: then the store's own transaction dispose can throw an InvalidOperationException in place of
    // the SqlException (issue 0417), in 3 of 1000 such drops on CI.
    [Fact]
    public async Task A_network_drop_and_refused_connects_degrade_the_group_and_its_job_runs_once_the_database_answers()
    {
        var observer = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await using var forwarder = TcpForwarder.Start(Upstream.Host, Upstream.Port);
        var dropped = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString)
            {
                DataSource = $"127.0.0.1,{forwarder.Port}",
                ApplicationName = ApplicationName(),
                ConnectTimeout = ConnectTimeoutSeconds,
            }.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "claim" && Interlocked.Exchange(ref dropped, 1) == 0)
                {
                    await forwarder.StopAsync();
                }
            },
        });
        var jobId = await EnqueueAsync(observer);

        using var host = BuildHost(store);
        var health = host.Services.GetRequiredService<BackWaveHealth>();
        await host.StartAsync();
        try
        {
            var cause = await WaitForDegradedAsync(health, "the network drop to mark the group degraded");
            output.WriteLine($"degraded by the drop: {cause}");

            foreach (var refused in await WatchNotHaltedAsync(health, TimeSpan.FromSeconds(ConnectTimeoutSeconds + 2)))
            {
                output.WriteLine($"degraded while refused: {refused}");
            }

            forwarder.Resume();
            // SqlClient's pool refuses opens for a blocking period of 5 s or more after a failed one.
            await WaitForSucceededAsync(observer, health, jobId, TimeSpan.FromSeconds(60));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // A KILL fails the store call that is running, and the store counts that fault as transient in its
    // backwave.store.faults metric, as the host classifies it.
    [Fact]
    public async Task A_killed_session_is_counted_as_a_transient_store_fault()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var application = ApplicationName();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = Named(SqlServerTestDatabase.ConnectionString, application),
            FaultHook = async (name, _) =>
            {
                if (name == "claim")
                {
                    await KillAsync(application, "open_transaction_count > 0");
                }
            },
        });
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", T0), T0);

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var fault = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.ClaimAsync(new ClaimRequest("w", ["default"], 1, TimeSpan.FromMinutes(1), T0)));

        output.WriteLine(Describe(fault));
        Assert.True(store.IsTransientFault(fault), Describe(fault));
        Assert.Equal(1, faults.Absorbed);
        Assert.Equal(0, faults.Terminal);
    }

    // A statement that waits past its command timeout fails with SqlClient's timeout (number -2). The wait, not
    // the statement, made it fail, so the next attempt can succeed.
    [Fact]
    public async Task A_command_timeout_is_a_transient_fault()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { CommandTimeout = 1 }.ConnectionString,
        });
        await using var rival = await SqlServerTestDatabase.OpenAsync();
        await using var holding = await BlockClaimsAsync(rival);

        var timeout = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.ClaimAsync(new ClaimRequest("w", ["default"], 1, TimeSpan.FromMinutes(1), T0)));

        output.WriteLine(Describe(timeout));
        Assert.Equal(-2, timeout.Number);
        Assert.True(store.IsTransientFault(timeout), Describe(timeout));
    }

    private static string ApplicationName() => $"bw-connection-loss-{Guid.NewGuid():N}";

    private static string Named(string connectionString, string application) =>
        new SqlConnectionStringBuilder(connectionString) { ApplicationName = application }.ConnectionString;

    private static async Task<Guid> EnqueueAsync(SqlServerJobStore observer) =>
        await new BackWaveClient(observer, Registry).EnqueueAsync(new ConnectionLossJob("lost"), DateTimeOffset.UtcNow);

    private static readonly JobRegistry Registry = new(
    [
        JobRegistration.Create<ConnectionLossJob, ConnectionLossHandler>(
            "connection-loss", ConnectionLossJsonContext.Default.ConnectionLossJob),
    ]);

    private static IHost BuildHost(SqlServerJobStore store)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddTransient<IJobHandler<ConnectionLossJob>, ConnectionLossHandler>();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .UseRegistry(Registry)
            .AddWorkerGroup(new WorkerGroupOptions
            {
                Name = Group,
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = PollInterval,
                MaxPollInterval = TimeSpan.Zero,
                LeaseDuration = TimeSpan.FromSeconds(30),
            }));
        return builder.Build();
    }

    private static async Task<SqlTransaction> BlockClaimsAsync(SqlConnection rival)
    {
        var transaction = (SqlTransaction)await rival.BeginTransactionAsync();
        await using var insert = new SqlCommand(
            "INSERT INTO backwave.queue_limits (queue, paused) VALUES ('default', 0)", rival, transaction);
        await insert.ExecuteNonQueryAsync();
        return transaction;
    }

    private static string BlockedBy(SqlConnection rival) =>
        $"session_id IN (SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = {rival.ServerProcessId})";

    private static async Task<int> KillAsync(string application, string condition)
    {
        await using var admin = await SqlServerTestDatabase.OpenAsync();
        var sessions = new List<short>();
        await using (var select = new SqlCommand(
            $"SELECT session_id FROM sys.dm_exec_sessions WHERE program_name = @application AND {condition}", admin))
        {
            select.Parameters.AddWithValue("application", application);
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                sessions.Add(reader.GetInt16(0));
            }
        }
        foreach (var session in sessions)
        {
            await using var kill = new SqlCommand($"KILL {session}", admin);
            await kill.ExecuteNonQueryAsync();
        }
        return sessions.Count;
    }

    private static async Task WaitForBlockedAsync(string application, SqlConnection rival, BackWaveHealth health)
    {
        await using var probe = await SqlServerTestDatabase.OpenAsync();
        await using var blocked = new SqlCommand(
            $"SELECT count(*) FROM sys.dm_exec_sessions WHERE program_name = @application AND {BlockedBy(rival)}", probe);
        blocked.Parameters.AddWithValue("application", application);
        await WaitForAsync(async () => (int)(await blocked.ExecuteScalarAsync())! > 0, health,
            "the claim to wait on the rival's lock", TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(20));
    }

    private static void AssertNotHalted(BackWaveHealth health)
    {
        var halted = health.HaltedGroups.TryGetValue(Group, out var halt)
            || health.PartiallyHaltedGroups.TryGetValue(Group, out halt);
        Assert.False(halted, $"the connection loss fail-stopped the group: {halt?.ExceptionType}: {halt?.Message}");
    }

    private static async Task WaitForAsync(
        Func<Task<bool>> condition, BackWaveHealth health, string description, TimeSpan timeout, TimeSpan interval)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            AssertNotHalted(health);
            if (await condition())
            {
                return;
            }
            await Task.Delay(interval);
        }
        AssertNotHalted(health);
        Assert.Fail($"Timed out waiting for: {description}");
    }

    private static async Task<string> WaitForDegradedAsync(BackWaveHealth health, string description)
    {
        var cause = "";
        await WaitForAsync(() => Task.FromResult(health.DegradedGroups.TryGetValue(Group, out cause!)), health,
            description, TimeSpan.FromSeconds(15), PollInterval / 40);
        return cause;
    }

    private static async Task<IReadOnlyCollection<string>> WatchNotHaltedAsync(BackWaveHealth health, TimeSpan duration)
    {
        var causes = new HashSet<string>(StringComparer.Ordinal);
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            AssertNotHalted(health);
            if (health.DegradedGroups.TryGetValue(Group, out var cause))
            {
                causes.Add(cause);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
        AssertNotHalted(health);
        return causes;
    }

    private static Task WaitForSucceededAsync(SqlServerJobStore observer, BackWaveHealth health, Guid jobId, TimeSpan timeout) =>
        WaitForAsync(async () => (await observer.GetJobAsync(jobId))?.State == JobState.Succeeded, health,
            $"job {jobId} to reach Succeeded", timeout, TimeSpan.FromMilliseconds(20));

    internal static string Describe(SqlException fault)
    {
        var errors = string.Join("; ", fault.Errors.Cast<SqlError>().Select(e => $"{e.Number}/class {e.Class}/state {e.State}"));
        var inner = new List<string>();
        for (var current = fault.InnerException; current is not null; current = current.InnerException)
        {
            inner.Add(current switch
            {
                System.Net.Sockets.SocketException socket => $"{current.GetType().Name}({socket.SocketErrorCode})",
                System.ComponentModel.Win32Exception win32 => $"{current.GetType().Name}({win32.NativeErrorCode})",
                _ => current.GetType().Name,
            });
        }
        return $"SqlException {fault.Number}/class {fault.Class} [{errors}] inner [{string.Join(" > ", inner)}]: {fault.Message}";
    }

    internal static class Upstream
    {
        private static readonly string DataSource =
            new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString).DataSource.Replace("tcp:", "", StringComparison.Ordinal);

        public static readonly string Host = DataSource.Split(',')[0];
        public static readonly int Port = DataSource.Contains(',') ? int.Parse(DataSource.Split(',')[1]) : 1433;
    }
}
