using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// Waits for store calls to block on a lock that a test holds open, so a race test knows each call waits on that
/// lock and is not just slow, and fails when a call finishes without waiting.
/// </summary>
internal static class OracleLockWaits
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const string BlockedBy = "SELECT COUNT(*) FROM v$session WHERE blocking_session = :holder";

    /// <summary>Returns once each of <paramref name="calls"/> waits on a lock that the session of <paramref name="holder"/> holds.</summary>
    public static async Task UntilBlockedByAsync(OracleConnection holder, params Task[] calls)
        => await UntilWaitingAsync(await SessionOfAsync(holder), BlockedBy, calls);

    /// <summary>
    /// A session that runs a call of its own takes no other command, so a test reads its id with
    /// <see cref="SessionOfAsync"/> before the call.
    /// </summary>
    public static Task UntilBlockedByAsync(int holderSession, params Task[] calls) => UntilWaitingAsync(holderSession, BlockedBy, calls);

    public static async Task<int> SessionOfAsync(OracleConnection connection)
    {
        await using var sid = new OracleCommand("SELECT SYS_CONTEXT('USERENV', 'SID') FROM dual", connection);
        return Convert.ToInt32(await sid.ExecuteScalarAsync());
    }

    /// <summary>
    /// Returns once each of <paramref name="calls"/> waits on a lock that the session of <paramref name="holder"/>
    /// holds, or on a lock of a session that waits on it, at any depth.
    /// </summary>
    public static async Task UntilQueuedBehindAsync(OracleConnection holder, params Task[] calls)
        => await UntilWaitingAsync(
            await SessionOfAsync(holder),
            "SELECT COUNT(*) FROM v$session START WITH blocking_session = :holder CONNECT BY NOCYCLE PRIOR sid = blocking_session",
            calls);

    private static async Task UntilWaitingAsync(int holderSession, string waiting, Task[] calls)
    {
        await using var probe = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await probe.OpenAsync();
        await using var blocked = new OracleCommand(waiting, probe);
        blocked.Parameters.Add("holder", holderSession);
        var deadline = DateTime.UtcNow + Timeout;
        while (Convert.ToInt32(await blocked.ExecuteScalarAsync()) < calls.Length)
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
