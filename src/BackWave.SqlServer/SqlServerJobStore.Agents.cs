using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// What the Agents capabilities share: the error numbers they map, the bounded insert-or-lock loop, the run and the
// current segment of a workflow, and the take of a run's inbox row.
public sealed partial class SqlServerJobStore
{
    // An insert-or-lock loop goes round again when another transaction inserts the row first or deletes it before
    // the lock. It gives up after a few tries instead of spinning while it holds its locks: the loop raises
    // InsertOrLockExhausted, and its caller rethrows it as InsertOrLockGaveUp. A SNAPSHOT transaction fails before
    // that, with 3960, at the first UPDATE of a row that another transaction wrote after the snapshot.
    private const int InsertOrLockTries = 5;
    private const int InsertOrLockExhaustedNumber = 51291;
    private const string InsertOrLockExhausted =
        "THROW 51291, N'A row that this call creates or locks cannot be locked. The call needs a READ COMMITTED, " +
        "REPEATABLE READ, or SERIALIZABLE transaction.', 1;";

    private static InvalidOperationException InsertOrLockGaveUp(SqlException exception) => new(exception.Message, exception);

    // 2627 and 2601: a primary key or a unique index refused a duplicate. With XACT_ABORT off the statement alone
    // rolls back, so the transaction goes on and can read or lock the row that won.
    private static bool IsDuplicate(SqlException exception) => exception.Number is 2627 or 2601;

    // 547: a statement conflicted with a constraint. It reads as a missing parent only on an insert into a table
    // whose only constraints are its foreign keys.
    private static bool IsMissingParent(SqlException exception) => exception.Number == 547;

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, options.Bounds.MaxMonitorPageSize);
    }

    // The Agents tables store their instants as UTC ticks.
    private static DateTimeOffset Instant(long utcTicks) => new(utcTicks, TimeSpan.Zero);

    // An exact text match. A SQL Server string comparison ignores trailing spaces, also under a BIN2 collation, so
    // 'a' = 'a ' holds; the lengths in bytes tell them apart. The parameter must be nvarchar for an nvarchar column,
    // or the lengths never match. On a key column the optimizer reads DATALENGTH(column) as the key's persisted
    // <column>_bytes, so the match still seeks.
    private static string SameText(string column, string parameter)
        => $"({column} = {parameter} AND DATALENGTH({column}) = DATALENGTH({parameter}))";

    // The run a workflow belongs to: the run id its $run index row names, or the workflow id when it has none.
    private static string RunOf(string workflowId) =>
        $"""
        COALESCE((SELECT TOP (1) a.run_id FROM backwave.agent_run_attributes a
                  WHERE a.workflow_id = {workflowId} AND a.[key] = N'{RunAttribute.RunKey}' AND a.run_id IS NOT NULL
                  ORDER BY a.[value]), {workflowId})
        """;

    // A statement that sets the variable `into`, which the batch declares as uniqueidentifier, to the run's current
    // segment from a workflow on: the end of its chain of continuations. A segment continues once, so the chain has
    // one end. A CTE cannot sit inside an expression, so this is a statement of its own, and a run can continue more
    // often than the default recursion limit of 100.
    private static string CurrentSegment(string workflowId, string into) =>
        $"""
        WITH bw_chain (workflow_id, depth) AS (
            SELECT CAST({workflowId} AS uniqueidentifier), 0
            UNION ALL
            SELECT c.continued_in, bw_chain.depth + 1
            FROM backwave.agent_run_continuations c JOIN bw_chain ON c.workflow_id = bw_chain.workflow_id)
        SELECT TOP (1) {into} = workflow_id FROM bw_chain ORDER BY depth DESC
        OPTION (MAXRECURSION 0);
        """;

    // Takes the inbox row of the run that `run` names, an expression over the batch's parameters, and returns the
    // run. The UPDATE holds the row's exclusive lock to the commit; the first take inserts the row, and a take that
    // loses the insert to another goes round. The take always writes, so in a SNAPSHOT transaction it fails with
    // 3960 when another transaction created or took the row after the snapshot, instead of acting on a stale inbox.
    private static string TakeInbox(string run) =>
        $"""
        DECLARE @bw_run uniqueidentifier = {run}, @bw_try int = 1;
        WHILE 1 = 1
        BEGIN
            UPDATE backwave.agent_inboxes WITH (ROWLOCK) SET takes = takes + 1 WHERE run_id = @bw_run;
            IF @@ROWCOUNT = 1 BREAK;
            BEGIN TRY
                INSERT INTO backwave.agent_inboxes (run_id) VALUES (@bw_run);
                BREAK;
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
            END CATCH;
            IF @bw_try = {InsertOrLockTries} {InsertOrLockExhausted}
            SET @bw_try += 1;
        END;
        SELECT @bw_run;
        """;

    private async ValueTask<Guid> TakeInboxAsync(
        SqlConnection connection, SqlTransaction transaction, string run, SqlParameter parameter,
        CancellationToken cancellationToken)
    {
        await using var command = Cmd(TakeInbox(run), connection, transaction);
        command.Parameters.Add(parameter);
        try
        {
            return (Guid)(await command.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        }
        catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
        {
            throw InsertOrLockGaveUp(exception);
        }
    }

    // The take of an inbox write, run as its lockFirst, before the write's savepoint, so that a caller's transaction
    // holds the run's inbox row to its commit, also when the write keeps nothing or fails.
    private Func<SqlConnection, SqlTransaction, ValueTask> InboxTake(
        string run, string parameter, Guid id, CancellationToken cancellationToken)
        => async (connection, transaction) =>
            await TakeInboxAsync(
                connection, transaction, run, new SqlParameter(parameter, System.Data.SqlDbType.UniqueIdentifier) { Value = id },
                cancellationToken).ConfigureAwait(false);
}
