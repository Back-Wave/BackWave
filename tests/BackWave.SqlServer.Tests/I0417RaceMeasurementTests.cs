using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

// Throwaway probe (issue 0408, do not merge): how often a store claim surfaces the SqlException versus the
// InvalidOperationException from its own transaction dispose (issue 0417), per fault shape.
[Collection("sqlserver")]
public sealed class I0417RaceMeasurementTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const int Iterations = 1000;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("fin-in-flight")]
    [InlineData("rst-in-flight")]
    [InlineData("kill-in-flight")]
    [InlineData("fin-between-statements")]
    [InlineData("kill-between-statements")]
    public async Task Measure(string shape)
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Iterations; i++)
        {
            var outcome = await OnceAsync(shape);
            counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
        }
        output.WriteLine($"I0417 {shape} n={Iterations}: " + string.Join("; ", counts.Select(kv => $"{kv.Value}x {kv.Key}")));
    }

    private static async Task<string> OnceAsync(string shape)
    {
        var application = $"bw-i0417-{Guid.NewGuid():N}";
        var viaForwarder = shape.StartsWith("fin", StringComparison.Ordinal) || shape.StartsWith("rst", StringComparison.Ordinal);
        var between = shape.EndsWith("between-statements", StringComparison.Ordinal);
        await using var forwarder = TcpForwarder.Start(SqlServerConnectionLossTests.Upstream.Host, SqlServerConnectionLossTests.Upstream.Port);
        var builder = new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString)
        {
            ApplicationName = application,
            Pooling = false,
            ConnectTimeout = 3,
        };
        if (viaForwarder)
        {
            builder.DataSource = $"127.0.0.1,{forwarder.Port}";
        }
        Func<Task> cut = shape switch
        {
            "fin-in-flight" or "fin-between-statements" => () => forwarder.StopAsync(),
            "rst-in-flight" => () => forwarder.StopAsync(reset: true),
            "kill-between-statements" => () => KillAsync(application, "open_transaction_count > 0"),
            _ => () => Task.CompletedTask,
        };
        var fired = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = builder.ConnectionString,
            FaultHook = between
                ? async (name, _) =>
                {
                    if (name == "claim" && Interlocked.Exchange(ref fired, 1) == 0)
                    {
                        await cut();
                    }
                }
                : null,
        });

        await using var rival = await SqlServerTestDatabase.OpenAsync();
        SqlTransaction? holding = between ? null : await SqlServerConnectionLossTests.BlockClaimsAsync(rival);
        var claim = Task.Run(async () =>
            await store.ClaimAsync(new ClaimRequest("w", ["default"], 1, TimeSpan.FromMinutes(1), T0)));
        try
        {
            if (!between)
            {
                await WaitUntilBlockedAsync(application, rival);
                if (shape == "kill-in-flight")
                {
                    await KillAsync(application, SqlServerConnectionLossTests.BlockedBy(rival));
                }
                else
                {
                    await cut();
                }
            }
            await claim;
            return "no fault";
        }
        catch (SqlException fault)
        {
            return $"SqlException {fault.Number}/{fault.Class} transient={store.IsTransientFault(fault)}";
        }
        catch (Exception other)
        {
            return $"{other.GetType().Name}: {other.Message}";
        }
        finally
        {
            if (holding is not null)
            {
                await holding.RollbackAsync();
                await holding.DisposeAsync();
            }
        }
    }

    private static async Task KillAsync(string application, string condition)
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
    }

    private static async Task WaitUntilBlockedAsync(string application, SqlConnection rival)
    {
        await using var probe = await SqlServerTestDatabase.OpenAsync();
        await using var blocked = new SqlCommand(
            $"SELECT count(*) FROM sys.dm_exec_sessions WHERE program_name = @application AND {SqlServerConnectionLossTests.BlockedBy(rival)}",
            probe);
        blocked.Parameters.AddWithValue("application", application);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while ((int)(await blocked.ExecuteScalarAsync())! == 0)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the claim never waited on the rival's lock");
            }
            await Task.Delay(10);
        }
    }
}
