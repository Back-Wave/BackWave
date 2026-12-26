using Npgsql;

namespace BackWave.Postgres;

// A role, a database or the connection string's Options can raise default_transaction_isolation, and a store
// statement outside a transaction runs at that default: at REPEATABLE READ or SERIALIZABLE a contended FOR UPDATE
// SKIP LOCKED claim fails with 40001. Npgsql sends a command with no transaction as one implicit transaction that
// ends at one Sync, and a SET of transaction_isolation as its first statement sets the level of the rest of the
// command, so the pin costs no round trip and does not outlive the command. SET TRANSACTION ISOLATION LEVEL would do
// the same but warns 25P01 on every call outside an explicit transaction. In a caller's NpgsqlTransaction or an
// ambient System.Transactions scope at READ COMMITTED the SET would change nothing, but at REPEATABLE READ or
// SERIALIZABLE it would fail with 25001 after the transaction's first query, or silently drop the level to READ
// COMMITTED before one.
internal static class PostgresIsolation
{
    private const string ReadCommitted = "SET transaction_isolation = 'read committed'; ";

    internal static NpgsqlCommand AtReadCommitted(NpgsqlCommand command)
    {
        if (OutsideAnyTransaction(command) && !command.CommandText.StartsWith(ReadCommitted, StringComparison.Ordinal))
        {
            command.CommandText = ReadCommitted + command.CommandText;
        }
        return command;
    }

    private static bool OutsideAnyTransaction(NpgsqlCommand command)
        => command.Transaction is null && System.Transactions.Transaction.Current is null;
}
