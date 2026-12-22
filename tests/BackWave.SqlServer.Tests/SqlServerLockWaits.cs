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
    public static Task UntilBlockedByAsync(SqlConnection holder, params Task[] calls)
        => UntilWaitingAsync(holder, "SELECT count(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder", calls);

    /// <summary>
    /// Returns once each of <paramref name="calls"/> waits on a lock that the session of <paramref name="holder"/>
    /// holds, or on a lock of a session that waits on it, at any depth.
    /// </summary>
    public static Task UntilQueuedBehindAsync(SqlConnection holder, params Task[] calls)
        => UntilWaitingAsync(
            holder,
            """
            WITH waiting (session_id, depth) AS (
                SELECT session_id, 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @holder
                UNION ALL
                SELECT r.session_id, waiting.depth + 1
                FROM sys.dm_exec_requests r JOIN waiting ON r.blocking_session_id = waiting.session_id
                WHERE waiting.depth < 8)
            SELECT count(DISTINCT session_id) FROM waiting
            """,
            calls);

    /// <summary>Returns once <paramref name="call"/>, which runs on the session of <paramref name="waiter"/>, waits on a lock of another session.</summary>
    public static Task UntilWaitsAsync(SqlConnection waiter, Task call)
        => UntilWaitingAsync(
            waiter, "SELECT count(*) FROM sys.dm_exec_requests WHERE session_id = @holder AND blocking_session_id > 0", [call]);

    private static async Task UntilWaitingAsync(SqlConnection holder, string waiting, Task[] calls)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using var blocked = new SqlCommand(waiting, probe);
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

    /// <summary>
    /// Returns once <paramref name="call"/> finishes or waits on a lock that the session of <paramref name="holder"/>
    /// holds, so a test can go on to act on either.
    /// </summary>
    public static async Task UntilDoneOrBlockedByAsync(SqlConnection holder, Task call)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow + Timeout;
        while (!call.IsCompleted && await WaitOnAsync(probe, holder) is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "The call neither finished nor waited on the lock that the holder's session holds.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Returns what <paramref name="call"/> returns, and fails the test, naming the lock, when the call waits on a lock
    /// that the session of <paramref name="holder"/> holds.
    /// </summary>
    public static async Task<T> WithoutWaitingOnAsync<T>(SqlConnection holder, Task<T> call)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow + Timeout;
        while (!call.IsCompleted)
        {
            if (await WaitOnAsync(probe, holder) is { } wait)
            {
                Assert.Fail($"The call waited on a lock that the holder's session holds: {wait}.");
            }
            Assert.True(DateTime.UtcNow < deadline, "The call did not finish.");
            await Task.Delay(20);
        }
        return await call;
    }

    /// <summary>
    /// Returns once each of <paramref name="calls"/> waits on a lock, whoever holds it. The tests of this database run
    /// one at a time, so every lock wait in it is the test's own.
    /// </summary>
    public static async Task UntilWaitingOnALockAsync(params Task[] calls)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using var waiting = new SqlCommand(
            "SELECT count(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type LIKE N'LCK[_]M[_]%'", probe);
        var deadline = DateTime.UtcNow + Timeout;
        while ((int)(await waiting.ExecuteScalarAsync())! < calls.Length)
        {
            if (calls.FirstOrDefault(call => call.IsCompleted) is { } finished)
            {
                await finished;
                Assert.Fail("A call finished without waiting on a lock.");
            }
            Assert.True(DateTime.UtcNow < deadline, $"Fewer than {calls.Length} sessions waited on a lock.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Returns once <paramref name="call"/> finishes or more than <paramref name="others"/> sessions wait on a lock,
    /// whoever holds it, so a test can go on to act on either. The tests of this database run one at a time, so every
    /// lock wait in it is the test's own.
    /// </summary>
    public static async Task UntilDoneOrWaitingOnALockAsync(Task call, int others)
    {
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using var waiting = new SqlCommand(
            "SELECT count(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type LIKE N'LCK[_]M[_]%'", probe);
        var deadline = DateTime.UtcNow + Timeout;
        while (!call.IsCompleted && (int)(await waiting.ExecuteScalarAsync())! <= others)
        {
            Assert.True(DateTime.UtcNow < deadline, "The call neither finished nor waited on a lock.");
            await Task.Delay(20);
        }
    }

    // The wait type and resource of a request that waits on the holder's session, or null when none does.
    private static async Task<string?> WaitOnAsync(SqlConnection probe, SqlConnection holder)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (1) wait_type + N' on ' + wait_resource FROM sys.dm_exec_requests WHERE blocking_session_id = @holder",
            probe);
        command.Parameters.AddWithValue("holder", holder.ServerProcessId);
        return await command.ExecuteScalarAsync() as string;
    }
}
