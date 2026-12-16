using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// Waits for store calls to block on a lock that a test holds open, so a race test knows each call waits on that
/// lock and is not just slow, and fails when a call finishes without waiting.
/// </summary>
internal static class SqlServerLockWaits
{
    // The server runs amd64 under emulation on some machines, so a call can take seconds to reach its lock.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Returns once each of <paramref name="calls"/> waits on a lock that the session of <paramref name="holder"/> holds.</summary>
    public static async Task UntilBlockedByAsync(SqlConnection holder, params Task[] calls)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using var blocked = new SqlCommand(
            "SELECT count(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder", probe);
        blocked.Parameters.AddWithValue("holder", holder.ServerProcessId);
        var deadline = DateTime.UtcNow + Timeout;
        while ((int)(await blocked.ExecuteScalarAsync())! < calls.Length)
        {
            if (calls.FirstOrDefault(call => call.IsCompleted) is { } finished)
            {
                await finished;
                Assert.Fail("A call finished without waiting on the lock that the holder's session holds.");
            }
            Assert.True(DateTime.UtcNow < deadline, $"Fewer than {calls.Length} sessions waited on the lock that the holder's session holds.");
            await Task.Delay(20);
        }
    }
}
