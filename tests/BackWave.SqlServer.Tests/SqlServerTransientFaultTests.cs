using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The host retries a transient store fault on the next poll and fail-stops the Worker Group on any other.
/// Microsoft.Data.SqlClient leaves IsTransient false on a deadlock victim (1205), so the adapter has to
/// classify it itself. Otherwise a deadlock that outlasts the store's bounded retry halts the group.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerTransientFaultTests
{
    [Fact]
    public async Task A_deadlock_victim_is_a_transient_fault_and_a_syntax_error_is_not()
    {
        IJobStore store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await using (var seed = new SqlConnection(SqlServerTestDatabase.ConnectionString))
        {
            await seed.OpenAsync();
            await using var insert = new SqlCommand(
                "INSERT INTO backwave.queue_limits (queue, paused) VALUES ('a', 0), ('b', 0)", seed);
            await insert.ExecuteNonQueryAsync();
        }

        var deadlock = await DeadlockVictimAsync();
        var syntax = await Assert.ThrowsAsync<SqlException>(async () =>
        {
            await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELEKT 1", connection);
            await command.ExecuteNonQueryAsync();
        });

        Assert.Equal(1205, deadlock.Number);
        var classifier = Assert.IsAssignableFrom<IStoreFaultClassifier>(store);
        Assert.True(classifier.IsTransientFault(deadlock));
        Assert.False(classifier.IsTransientFault(syntax));
    }

    // Two sessions lock the two rows in opposite order, so SQL Server must kill one of them.
    private static async Task<SqlException> DeadlockVictimAsync()
    {
        await using var first = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await using var second = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await first.OpenAsync();
        await second.OpenAsync();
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
}
