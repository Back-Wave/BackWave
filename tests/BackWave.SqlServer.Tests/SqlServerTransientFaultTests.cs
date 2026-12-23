using System.ComponentModel;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.SqlServer.Tests;

public sealed record DeadlockProbe(string Name);

public sealed class DeadlockProbeHandler(DeadlockProbeRecorder recorder) : IJobHandler<DeadlockProbe>
{
    public Task HandleAsync(DeadlockProbe job, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Handled.TrySetResult(job.Name);
        return Task.CompletedTask;
    }
}

public sealed class DeadlockProbeRecorder
{
    public TaskCompletionSource<string> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[JsonSerializable(typeof(DeadlockProbe))]
internal sealed partial class DeadlockProbeJsonContext : JsonSerializerContext;

/// <summary>
/// The host retries a transient store fault on the next poll and fail-stops the Worker Group on any other.
/// Microsoft.Data.SqlClient leaves IsTransient false on every SqlException, so the adapter classifies SQL Server
/// faults itself: a deadlock victim, a broken, killed or reset connection, an outage at connect, a failover and a
/// timeout read transient, and a permanent fault stays terminal. Otherwise a deadlock that outlasts the store's
/// bounded retry, or a dropped connection, halts the group.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerTransientFaultTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly SqlServerJobStore Classifier = new(new SqlServerStoreOptions
    {
        ConnectionString = SqlServerTestDatabase.ConnectionString,
    });

    // Transient: SqlClient's timeout, a session killed while its statement runs, and the server numbers of
    // SqlClient's own default transient list.
    public static TheoryData<int, bool> ErrorNumbers()
    {
        int[] transient =
        [
            -2, 596, 1204, 1205, 1222, 4060, 4221, 10928, 10929, 40143, 40197, 40501, 40540, 40613, 42108, 42109,
            49918, 49919, 49920,
        ];
        int[] terminal =
        [
            0, 20, 50000,
            // Windows network codes that are also SQL Server messages of severity 15 or 16.
            121, 233, 258, 10053, 10054, 11001,
            // Permanent class 20 faults: assertion, version, metadata corruption, encryption mismatch, Azure quota,
            // reauthentication.
            3624, 948, 950, 959, 427, 6559, 1509, 7102, 204, 8648, 17802, 17819, 17821, 17835, 40544, 40623,
            // Constraint violations, syntax errors, and a failed login.
            2627, 2601, 547, 515, 102, 2812, 18456,
        ];
        var table = new TheoryData<int, bool>();
        foreach (var number in transient)
        {
            table.Add(number, true);
        }
        foreach (var number in terminal)
        {
            table.Add(number, false);
        }
        return table;
    }

    [Theory]
    [MemberData(nameof(ErrorNumbers))]
    public void An_error_number_reads_transient_only_for_a_timeout_a_killed_session_and_a_retryable_server_error(
        int number, bool transient)
        => Assert.Equal(transient, SqlServerFaultCodes.IsTransientNumber(number));

    // Inner exception shapes that the CI database cannot raise: the Windows codes of SqlClient's native network
    // layer, a socket error under an IOException, and the TLS and I/O faults that must stay terminal.
    public static TheoryData<string, Exception, bool> InnerExceptions => new()
    {
        { "Win32Exception 10054 connection reset", new Win32Exception(10054), true },
        { "Win32Exception 10053 connection aborted", new Win32Exception(10053), true },
        { "Win32Exception 64 network name no longer available", new Win32Exception(64), true },
        { "Win32Exception 121 semaphore timeout", new Win32Exception(121), true },
        { "Win32Exception 233 no process on the pipe", new Win32Exception(233), true },
        { "IOException > SocketException ConnectionReset", new IOException("reset", new SocketException((int)SocketError.ConnectionReset)), true },
        { "AuthenticationException", new AuthenticationException("untrusted certificate"), false },
        { "IOException with no inner", new IOException("unexpected EOF"), false },
        { "IOException > AuthenticationException", new IOException("handshake", new AuthenticationException("untrusted certificate")), false },
        { "SocketException AccessDenied", new SocketException((int)SocketError.AccessDenied), false },
        { "Win32Exception 5 access denied", new Win32Exception(5), false },
    };

    [Theory]
    [MemberData(nameof(InnerExceptions))]
    public void An_inner_exception_reads_as_connection_loss_only_for_a_network_error_and_never_for_a_TLS_failure(
        string _, Exception cause, bool lost)
        => Assert.Equal(lost, SqlServerFaultCodes.IsConnectionLoss(cause));

    // Each endpoint is one outage as a connect meets it during a network drop or a failover. The shape in each
    // comment is the one measured on Linux CI. A network can report the same outage another way, so the test
    // asserts that the fault is transient, not that it has this shape.
    public static TheoryData<string> Outages =>
    [
        // Nothing listens on the port (the database is down or restarting). 0/class 20, inner SocketException(Success).
        "127.0.0.1,1",
        // The host name does not resolve (a DNS or network outage). DNS never resolves the .invalid domain.
        // 11001/class 20, inner SocketException(HostNotFound).
        "bw-no-such-host.invalid,1433",
        // The host does not answer, so the connect times out. 192.0.2.1 is in TEST-NET-1, which no network routes.
        // 258/class 20, inner Win32Exception(258).
        "192.0.2.1,1433",
    ];

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task A_network_outage_at_connect_is_a_transient_fault(string dataSource)
    {
        var fault = await Assert.ThrowsAsync<SqlException>(() => RunAsync("SELECT 1", b => b.DataSource = dataSource));

        output.WriteLine(SqlServerConnectionLossTests.Describe(fault));
        Assert.True(Classifier.IsTransientFault(fault), SqlServerConnectionLossTests.Describe(fault));
    }

    // Azure SQL answers 4060 while a database fails over. A box SQL Server answers it for a database that does not
    // exist, which is how this test raises it.
    [Fact]
    public async Task An_unknown_database_is_a_transient_fault()
    {
        var fault = await Assert.ThrowsAsync<SqlException>(() =>
            RunAsync("SELECT 1", b => b.InitialCatalog = $"bw_no_such_database_{Guid.NewGuid():N}"));

        output.WriteLine(SqlServerConnectionLossTests.Describe(fault));
        Assert.Equal(4060, fault.Number);
        Assert.True(Classifier.IsTransientFault(fault), SqlServerConnectionLossTests.Describe(fault));
    }

    public static TheoryData<string, Func<Task>> PermanentFaults => new()
    {
        // The test server's certificate is self-signed. -2146893019/class 20, inner AuthenticationException.
        {
            "untrusted TLS certificate", () => RunAsync("SELECT 1", b =>
            {
                b.Encrypt = SqlConnectionEncryptOption.Mandatory;
                b.TrustServerCertificate = false;
            })
        },
        { "wrong password (18456)", () => RunAsync("SELECT 1", b => b.Password = "not-the-password") },
        // A fatal error the server sends. Its errors are 50000/20, 2745/16, 596/21 and 0/20, so the 596 that
        // follows must not make it read as a killed session.
        { "RAISERROR at severity 20", () => RunAsync("RAISERROR('fatal', 20, 1) WITH LOG") },
        {
            "duplicate key (2627)",
            () => RunAsync("CREATE TABLE #dup (id int PRIMARY KEY); INSERT INTO #dup VALUES (1); INSERT INTO #dup VALUES (1);")
        },
    };

    [Theory]
    [MemberData(nameof(PermanentFaults))]
    public async Task A_permanent_fault_is_not_a_transient_fault(string _, Func<Task> raise)
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();

        var fault = await Assert.ThrowsAsync<SqlException>(raise);

        output.WriteLine(SqlServerConnectionLossTests.Describe(fault));
        Assert.False(Classifier.IsTransientFault(fault), SqlServerConnectionLossTests.Describe(fault));
    }

    // The network resets or closes the connection while a statement waits on the server, as a firewall or a
    // failover that drops the flow does. The connection reaches the database only through a loopback forwarder,
    // so the test can cut it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_cut_while_a_statement_runs_is_a_transient_fault(bool reset)
    {
        var application = $"bw-connection-cut-{Guid.NewGuid():N}";
        await using var forwarder = TcpForwarder.Start(
            SqlServerConnectionLossTests.Upstream.Host, SqlServerConnectionLossTests.Upstream.Port);

        var running = Assert.ThrowsAsync<SqlException>(() => RunAsync("WAITFOR DELAY '00:00:30'", builder =>
        {
            builder.DataSource = $"127.0.0.1,{forwarder.Port}";
            builder.ApplicationName = application;
        }));
        await WaitUntilWaitingAsync(application);
        await forwarder.StopAsync(reset);
        var fault = await running;

        output.WriteLine(SqlServerConnectionLossTests.Describe(fault));
        Assert.True(Classifier.IsTransientFault(fault), SqlServerConnectionLossTests.Describe(fault));
    }

    // An idle connection dies, and SqlClient's own reconnect fails because the database still does not answer, as
    // in a failover that outlasts the reconnect. SqlClient wraps the failed attempt's fault in its reconnect failure.
    [Fact]
    public async Task A_failed_reconnect_of_a_dropped_idle_connection_is_a_transient_fault()
    {
        await using var forwarder = TcpForwarder.Start(
            SqlServerConnectionLossTests.Upstream.Host, SqlServerConnectionLossTests.Upstream.Port);
        var builder = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString)
        {
            DataSource = $"127.0.0.1,{forwarder.Port}",
            Pooling = false,
            ConnectTimeout = 3,
            ConnectRetryCount = 1,
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync();
        await forwarder.StopAsync();

        var fault = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());

        output.WriteLine(SqlServerConnectionLossTests.Describe(fault));
        Assert.IsType<SqlException>(fault.InnerException);
        Assert.True(Classifier.IsTransientFault(fault), SqlServerConnectionLossTests.Describe(fault));
    }

    [Fact]
    public async Task A_deadlock_victim_is_a_transient_fault_and_a_syntax_error_is_not()
    {
        IJobStore store = await SqlServerTestDatabase.CreateFreshStoreAsync();

        var deadlock = await DeadlockVictimAsync();
        var syntax = await Assert.ThrowsAsync<SqlException>(async () =>
        {
            await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELEKT 1", connection);
            await command.ExecuteNonQueryAsync();
        });

        Assert.Equal(1205, deadlock.Number);
        Assert.False(deadlock.IsTransient);
        var classifier = Assert.IsAssignableFrom<IStoreFaultClassifier>(store);
        Assert.True(classifier.IsTransientFault(deadlock));
        Assert.False(classifier.IsTransientFault(syntax));
    }

    [Fact]
    public async Task A_deadlock_the_retry_gives_up_on_is_counted_as_a_transient_store_fault()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var store = DeadlockingClaims(deadlock, () => true);
        await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "t", "{}"u8.ToArray(), "default", T0), T0);

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var thrown = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.ClaimAsync(new ClaimRequest("w", ["default"], 1, TimeSpan.FromMinutes(1), T0)));

        Assert.Equal(1205, thrown.Number);
        Assert.Equal(4, faults.Absorbed);
        Assert.Equal(0, faults.Terminal);
    }

    [Fact]
    public async Task A_retention_sweep_the_retry_gives_up_on_counts_its_last_deadlock_too()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "workflow-prune" ? Task.FromException(deadlock) : Task.CompletedTask,
        });

        using var faults = new SqlServerConcurrentMaintenanceTests.StoreFaultCounter();
        var thrown = await Assert.ThrowsAsync<SqlException>(async () =>
            await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));

        Assert.Equal(1205, thrown.Number);
        Assert.Equal(4, faults.Absorbed);
        Assert.Equal(0, faults.Terminal);
    }

    [Fact]
    public async Task A_deadlock_that_outlasts_the_retry_degrades_the_worker_group_and_never_halts_it()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var deadlock = await DeadlockVictimAsync();
        var deadlocking = true;
        var store = DeadlockingClaims(deadlock, () => Volatile.Read(ref deadlocking));

        var recorder = new DeadlockProbeRecorder();
        var provider = new ServiceCollection()
            .AddSingleton(recorder)
            .AddTransient<IJobHandler<DeadlockProbe>, DeadlockProbeHandler>()
            .BuildServiceProvider();
        var registry = new JobRegistry(
        [
            JobRegistration.Create<DeadlockProbe, DeadlockProbeHandler>(
                "deadlock-probe", DeadlockProbeJsonContext.Default.DeadlockProbe),
        ]);
        var health = new BackWaveHealth();
        var service = new WorkerGroupService(
            new WorkerGroupOptions
            {
                Name = "deadlocked-workers",
                Policy = new DispatchPolicy.Strict(["default"]),
                PollInterval = TimeSpan.FromMilliseconds(200),
                LeaseDuration = TimeSpan.FromSeconds(30),
            },
            store, registry,
            provider.GetRequiredService<IServiceScopeFactory>(),
            health, NullLogger<WorkerGroupService>.Instance);
        await new BackWaveClient(store, registry).EnqueueAsync(new DeadlockProbe("deadlocked"), DateTimeOffset.UtcNow);

        try
        {
            await service.StartAsync(CancellationToken.None);

            await WaitUntilAsync(() => health.DegradedGroups.ContainsKey("deadlocked-workers"));
            Assert.False(health.HaltedGroups.ContainsKey("deadlocked-workers"), "a deadlock must not fail-stop the group");
            Assert.False(recorder.Handled.Task.IsCompleted, "nothing runs while every claim deadlocks");

            Volatile.Write(ref deadlocking, false);
            Assert.Equal("deadlocked", await recorder.Handled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitUntilAsync(() => !health.DegradedGroups.ContainsKey("deadlocked-workers"));
            Assert.False(health.HaltedGroups.ContainsKey("deadlocked-workers"));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // Every claim attempt, retries included, loses the same real deadlock until deadlocking turns false.
    private static SqlServerJobStore DeadlockingClaims(SqlException deadlock, Func<bool> deadlocking) => new(
        new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "claim" && deadlocking() ? Task.FromException(deadlock) : Task.CompletedTask,
        });

    // Two sessions lock the two rows in opposite order, so SQL Server must kill one of them.
    private static async Task<SqlException> DeadlockVictimAsync()
    {
        await using var first = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await using var second = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await first.OpenAsync();
        await second.OpenAsync();
        await using (var seed = new SqlCommand(
            "INSERT INTO backwave.queue_limits (queue, paused) VALUES ('a', 0), ('b', 0)", first))
        {
            await seed.ExecuteNonQueryAsync();
        }
        await using var firstTx = (SqlTransaction)await first.BeginTransactionAsync();
        await using var secondTx = (SqlTransaction)await second.BeginTransactionAsync();
        await Update(first, firstTx, "a");
        await Update(second, secondTx, "b");

        var results = await Task.WhenAll(Capture(Update(first, firstTx, "b")), Capture(Update(second, secondTx, "a")));
        return Assert.Single(results.OfType<SqlException>());

        static async Task<Exception?> Capture(Task update)
        {
            try
            {
                await update;
                return null;
            }
            catch (SqlException exception)
            {
                return exception;
            }
        }
    }

    private static async Task Update(SqlConnection connection, SqlTransaction transaction, string queue)
    {
        await using var command = new SqlCommand(
            "UPDATE backwave.queue_limits SET paused = 1 WHERE queue = @queue", connection, transaction);
        command.Parameters.AddWithValue("queue", queue);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task RunAsync(string sql, Action<SqlConnectionStringBuilder>? edit = null)
    {
        var builder = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false, ConnectTimeout = 3 };
        edit?.Invoke(builder);
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitUntilWaitingAsync(string application)
    {
        await using var probe = await SqlServerTestDatabase.OpenAsync();
        await using var waiting = new SqlCommand(
            """
            SELECT count(*) FROM sys.dm_exec_requests AS r
            JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
            WHERE s.program_name = @application AND r.wait_type = 'WAITFOR'
            """,
            probe);
        waiting.Parameters.AddWithValue("application", application);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while ((int)(await waiting.ExecuteScalarAsync())! == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the statement never started to wait");
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !condition())
        {
            await Task.Delay(50);
        }
        Assert.True(condition(), "condition was not met within the timeout");
    }
}
