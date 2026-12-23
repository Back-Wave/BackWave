using System.ComponentModel;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// The single source of truth for which SqlException the SQL Server store tags transient. SqlClient 6.1.1 leaves
// DbException.IsTransient false on every SqlException. The shapes named here were measured against SQL Server 2022
// with SqlClient 6.1.1 on Linux, where SqlClient uses its managed network layer. The Windows shapes come from the
// SqlClient source.
//
// SqlException.Number and .Class belong to the first error alone. A fatal error that the session's own statement
// raises (RAISERROR at severity 20) is followed by 596 in the same exception, so every rule reads the first error.
//
// Error numbers (IsTransientNumber):
//   -2     SqlClient's command or reconnect timeout. The wait failed the call, not the statement.
//   596    the session was killed while its statement ran (a KILL, or a failover that ends the session)
//   1204   no lock resource free now          1205  deadlock victim          1222  lock request timeout
//   4060   cannot open the database (Azure SQL returns it while a database fails over)
//   4221   a read-secondary replica is not ready for logins yet
//   10928  Azure SQL resource limit reached   10929 Azure SQL server too busy
//   40143 / 40197 / 40540  Azure SQL failover or service upgrade
//   40501  Azure SQL service busy             40613 database not currently available
//   42108 / 42109          Azure Synapse SQL pool paused / warming up
//   49918 / 49919 / 49920  Azure SQL not enough resources / too many operations in progress
// These are the server numbers of SqlClient's own default transient list. That list also holds 233, 997 and
// 10060, which are Windows codes, so they match only through an inner exception (IsConnectionLoss). The same
// holds for 121, 233, 258, 10053, 10054 and 11001: as a bare number each one is also a SQL Server message for a
// programming or data error (sys.messages, severity 15 or 16).
// 4060 also answers a mistyped database name and a login with no access to the database. Such a mistake
// degrades the group and never halts it.
// 4014 and 17900 are left out: the server writes them to its own log when the network fails under an
// established connection, and the client sees its own network fault instead (none of the measured drops
// carried either number).
//
// SqlClient's own faults (IsTransient):
//   An inner SqlException is SqlClient's reconnect failure, which wraps the last attempt, so that attempt decides.
//   No inner exception, number 0 and class 20 or more: SqlClient found the open connection broken. The measured
//   cases are a KILL between two statements ("transport-level error", "Connection was terminated", "The
//   connection is broken and recovery is not possible") and a network drop. An error token that the server
//   sends never has number 0, so a server-sent fatal error such as RAISERROR at severity 20 stays terminal.
//   Accepted residual: SqlClient raises the same shape for a few other faults. While it opens a connection:
//   a Data Source it cannot parse, a routing error, a prelogin error, an Azure managed identity failure, a user
//   instance failure, and MultiSubnetFailover together with a failover partner. After it: a statement that the
//   server ends with its done-with-server-error flag and no error token, which SqlClient reports as "A severe
//   error occurred on the current command" and the server follows by closing the connection. Only the message
//   text tells them from a broken connection, and the text of a prelogin error also covers a server that is too
//   busy or out of connections. So they degrade the group instead of halting it.
//
// Inner exceptions (IsConnectionLoss):
//   SocketException: the managed layer on Linux reports a refused connect and an unknown instance name with
//   SocketError.Success.
//   Win32Exception that is not a SocketException, by NativeErrorCode (the native layer on Windows, and the
//   managed layer's connect timeout, 258):
//     64    network name no longer available   121   semaphore timeout     233   no process on the pipe
//     258   wait timeout                       997   overlapped I/O pending
//     10050 network down        10051 network unreachable    10052 network reset     10053 connection aborted
//     10054 connection reset    10057 not connected          10058 socket shut down  10060 connection timed out
//     10061 connection refused  10064 host down              10065 host unreachable  11001 host not found
//     11002 host not found, try again
//   A mistyped host name (HostNotFound, 11001) and an unknown instance name read as connection loss too, so they
//   degrade the group and never halt it.
//   An AuthenticationException anywhere in the chain is a failed TLS handshake (an untrusted certificate or a
//   host name mismatch), which a retry cannot fix. An IOException with no socket error under it, as when the
//   server ends a TLS handshake, stays terminal too. On Windows, a TLS protocol mismatch at prelogin can come
//   back as a connection reset (10054) instead, and then it degrades the group.
internal static class SqlServerFaultCodes
{
    internal static bool IsTransient(SqlException fault) =>
        IsTransientNumber(fault.Number) || fault.InnerException switch
        {
            SqlException inner => IsTransient(inner),
            null => fault.Number == 0 && fault.Class >= 20,
            var cause => IsConnectionLoss(cause),
        };

    internal static bool IsTransientNumber(int number) => number is
        -2 or 596 or 1204 or 1205 or 1222 or 4060 or 4221 or 10928 or 10929 or 40143 or 40197 or 40501 or 40540
        or 40613 or 42108 or 42109 or 49918 or 49919 or 49920;

    internal static bool IsConnectionLoss(Exception cause)
    {
        var lost = false;
        for (var current = cause; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AuthenticationException:
                    return false;
                case SocketException socket:
                    lost |= socket.SocketErrorCode is SocketError.Success or SocketError.ConnectionRefused
                        or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut
                        or SocketError.HostUnreachable or SocketError.HostDown or SocketError.HostNotFound
                        or SocketError.TryAgain or SocketError.NetworkUnreachable or SocketError.NetworkDown
                        or SocketError.NetworkReset or SocketError.NotConnected or SocketError.Shutdown;
                    break;
                case Win32Exception win32:
                    lost |= win32.NativeErrorCode is 64 or 121 or 233 or 258 or 997 or 10050 or 10051 or 10052
                        or 10053 or 10054 or 10057 or 10058 or 10060 or 10061 or 10064 or 10065 or 11001 or 11002;
                    break;
            }
        }
        return lost;
    }
}
