using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// A pooled connection keeps the last isolation level set on it, also by an app on the same connection string, and
// READPAST raises error 650 outside READ COMMITTED and REPEATABLE READ. The counted execute wrappers call this for
// every store statement. A statement in a transaction keeps the transaction's level: SqlClient begins a transaction
// with no level at READ COMMITTED, and a caller's transaction or ambient scope belongs to the caller. SqlClient refuses
// a command with no transaction on a connection with a pending SqlTransaction, so the SET never lands in one.
internal static class SqlServerIsolation
{
    private const string ReadCommitted = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; ";

    internal static SqlCommand AtReadCommitted(SqlCommand command)
    {
        if (OutsideAnyTransaction(command) && !command.CommandText.StartsWith(ReadCommitted, StringComparison.Ordinal))
        {
            command.CommandText = ReadCommitted + command.CommandText;
        }
        return command;
    }

    private static bool OutsideAnyTransaction(SqlCommand command)
        => command.Transaction is null && System.Transactions.Transaction.Current is null;
}
