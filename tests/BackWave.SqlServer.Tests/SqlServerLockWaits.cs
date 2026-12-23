using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

internal static class SqlServerLockWaits
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static Task UntilBlockedByAsync(SqlConnection holder, params Task[] calls)
        => UntilWaitingAsync(holder, "SELECT count(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder", calls);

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

    // The tests of this database run one at a time, so every lock wait in it is the test's own. This and
    // UntilDoneOrWaitingOnALockAsync rely on it.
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

    // A transaction whose connection still runs a call cannot roll back: SqlClient throws "The connection does not
    // support MultipleActiveResultSets", and when that happens in the test's disposal it replaces the test's first
    // fault. A failed test calls this before it rethrows. Rolling back the transactions whose calls ended releases the
    // locks the other calls wait for, and once every call ends, the disposal rolls back the rest.
    public static async Task UnwindAsync(params (SqlTransaction Transaction, Task Call)[] sessions)
    {
        foreach (var (transaction, _) in sessions.Where(session => session.Call.IsCompleted && session.Transaction.Connection is not null))
        {
            await transaction.RollbackAsync();
        }
        await Task.WhenAny(Task.WhenAll(sessions.Select(session => session.Call)), Task.Delay(Timeout));
    }

    private static async Task<string?> WaitOnAsync(SqlConnection probe, SqlConnection holder)
    {
        await using var command = new SqlCommand(
            "SELECT TOP (1) wait_type + N' on ' + wait_resource FROM sys.dm_exec_requests WHERE blocking_session_id = @holder",
            probe);
        command.Parameters.AddWithValue("holder", holder.ServerProcessId);
        return await command.ExecuteScalarAsync() as string;
    }
}
