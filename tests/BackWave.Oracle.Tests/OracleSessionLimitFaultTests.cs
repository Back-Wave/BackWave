using BackWave.Hosting;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// A database at a session or process limit refuses the store's logon until a session ends, so the worker group
/// must degrade and retry, not halt until the process restarts. ORA-02391 comes from a profile's
/// <c>SESSIONS_PER_USER</c>, ORA-00018 from the instance's <c>SESSIONS</c> and ORA-00020 from its <c>PROCESSES</c>.
/// </summary>
[Collection("oracle")]
public sealed class OracleSessionLimitFaultTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const string Schema = "bw_limit";
    private const string Profile = "bw_one_session";

    private static readonly string SchemaConnectionString =
        new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString)
        {
            UserID = Schema,
            Password = OracleTestDatabase.SchemaPassword(Schema),
            MinPoolSize = 0,
            ConnectionTimeout = 3,
        }.ConnectionString;

    public async Task InitializeAsync()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await AdminAsync($"DROP PROFILE {Profile} CASCADE", toleratedError: 2380);
        await AdminAsync($"CREATE PROFILE {Profile} LIMIT SESSIONS_PER_USER 1");
        await AdminAsync($"ALTER USER {Schema} PROFILE {Profile}");
    }

    public async Task DisposeAsync()
    {
        using (var any = new OracleConnection(SchemaConnectionString))
        {
            OracleConnection.ClearPool(any);
        }
        await OracleTestDatabase.DropUserAsync(Schema);
        await AdminAsync($"DROP PROFILE {Profile} CASCADE", toleratedError: 2380);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(20)]
    [InlineData(2391)]
    public async Task The_store_classifies_a_session_or_process_limit_transient(int number)
    {
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var raise = connection.CreateCommand();
        raise.CommandText = $"DECLARE e EXCEPTION; PRAGMA EXCEPTION_INIT(e, -{number}); BEGIN RAISE e; END;";
        var fault = await Assert.ThrowsAsync<OracleException>(() => raise.ExecuteNonQueryAsync());

        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = OracleTestDatabase.ConnectionString });
        Assert.Equal(number, fault.Number);
        Assert.True(store.IsTransientFault(fault), $"ORA-{fault.Number} must classify transient");
    }

    [Fact]
    public async Task A_store_logon_over_the_users_session_limit_degrades_the_worker_group_instead_of_halting_it()
    {
        await using var holder = new OracleConnection(SchemaConnectionString + ";Pooling=false");
        await holder.OpenAsync();
        var store = new OracleJobStore(new OracleStoreOptions { ConnectionString = SchemaConnectionString, SchemaName = Schema });

        var fault = await Assert.ThrowsAsync<OracleException>(async () =>
            await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow)));
        output.WriteLine($"ORA-{fault.Number}: {fault.Message}");
        Assert.Equal(2391, fault.Number);

        using var host = OracleTransientFaultTests.BuildHost(store);
        var health = host.Services.GetRequiredService<BackWaveHealth>();
        await host.StartAsync();
        try
        {
            var cause = await OutageTestSupport.WaitForDegradedAsync(health, OracleTransientFaultTests.Group, "the session limit");
            output.WriteLine($"degraded: {cause}");
            Assert.Contains("ORA-02391", cause);
            OutageTestSupport.AssertNotHalted(health, OracleTransientFaultTests.Group);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static async Task AdminAsync(string sql, int? toleratedError = null)
    {
        await using var admin = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await admin.OpenAsync();
        await using var command = new OracleCommand(sql, admin);
        try
        {
            await command.ExecuteNonQueryAsync();
        }
        catch (OracleException exception) when (exception.Number == toleratedError)
        {
        }
    }
}
