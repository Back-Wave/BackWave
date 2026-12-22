using System.Globalization;
using BackWave.Conformance;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerCallerTransactionTests
{
    private const int ConstraintConflict = 547;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("enqueue a job")]
    [InlineData("enqueue a workflow")]
    [InlineData("reschedule a job")]
    public async Task AWriteThatFailsAfterItsFirstStatement_LeavesNoneOfItsWrites_AndTheCallersEarlierWriteCommits(string write)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (failingTable, act) = await ArrangeAsync(store, write);
        await ResetCallersOrdersAsync();
        var before = await RowsAsync();
        var order = Guid.NewGuid();

        await using (await FailWritesToAsync(failingTable))
        {
            await using var connection = await OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var insert = new SqlCommand("INSERT INTO dbo.callers_orders (order_id) VALUES (@id)", connection, transaction))
            {
                insert.Parameters.AddWithValue("id", order);
                await insert.ExecuteNonQueryAsync();
            }
            var error = await Assert.ThrowsAsync<SqlException>(() => act(transaction));
            Assert.Equal(ConstraintConflict, error.Number);
            await transaction.CommitAsync();
        }

        Assert.Equal(before, await RowsAsync());
        Assert.Equal([order], await CallersOrdersAsync());
    }

    [Fact]
    public async Task AWorkflowEnqueueThatFindsADuplicateMemberPartway_LeavesNoneOfItsWrites()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var first = Job("members");
        var second = Job("members") with { Parents = [first.JobId] };
        var racing = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "workflow-apply")
                {
                    Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(second with { Parents = [] }, T0));
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = await OpenAsync())
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            Assert.Equal(WorkflowEnqueueResult.DuplicateMember, await racing.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [first, second] }, T0, transaction));
            await transaction.CommitAsync();
        }

        var after = await RowsAsync();
        Assert.All(after.Except(before), row => Assert.Contains(second.JobId.ToString("D"), row));
        Assert.DoesNotContain(after, row => row.Contains(first.JobId.ToString("D"), StringComparison.Ordinal));
    }

    // The rival's uncommitted member passes the insert's NOT EXISTS guard, so the member insert waits on its key and
    // fails with 2627 once the rival commits. Under XACT_ABORT ON that error ends the caller's whole transaction.
    [Fact]
    public async Task AWorkflowEnqueueThatLosesAMemberInsertRaceUnderXactAbortOn_ReturnsDuplicateMember_AndKeepsNothing()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var first = Job("members");
        var second = Job("members") with { Parents = [first.JobId] };
        await using var rival = await OpenAsync();
        await using var rivalTransaction = (SqlTransaction)await rival.BeginTransactionAsync();
        short session = 0;
        Task? commitRival = null;
        var racing = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "workflow-apply")
                {
                    Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(second with { Parents = [] }, T0, rivalTransaction));
                    commitRival = CommitOnceBlockedAsync(session, rivalTransaction);
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = await OpenAsync())
        {
            session = await SessionOfAsync(connection);
            await using (var set = new SqlCommand("SET XACT_ABORT ON", connection))
            {
                await set.ExecuteNonQueryAsync();
            }
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            Assert.Equal(WorkflowEnqueueResult.DuplicateMember, await racing.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [first, second] }, T0, transaction));
            Assert.Null(transaction.Connection);
            await commitRival!;
        }

        var after = await RowsAsync();
        Assert.All(after.Except(before), row => Assert.Contains(second.JobId.ToString("D"), row));
        Assert.DoesNotContain(after, row => row.Contains(first.JobId.ToString("D"), StringComparison.Ordinal));
    }

    private static async Task CommitOnceBlockedAsync(short session, SqlTransaction transaction)
    {
        await using var probe = await OpenAsync();
        await using var blocked = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @session AND blocking_session_id <> 0", probe);
        blocked.Parameters.AddWithValue("session", session);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((int)(await blocked.ExecuteScalarAsync())! == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The member insert never waited on the rival's row.");
            await Task.Delay(20);
        }
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AWriteWhoseRollbackFails_ThrowsTheWritesOwnFault()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        SqlConnection? callers = null;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "enqueue")
                {
                    await callers!.CloseAsync();
                    throw new FaultInjectedException(name);
                }
            },
        });
        await using var connection = await OpenAsync();
        callers = connection;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await store.EnqueueAsync(Job("enqueued"), T0, transaction));
    }

    [Fact]
    public async Task AWriteWhoseSessionIsKilledPartway_ThrowsItsOwnFault_AndLeavesNoneOfItsWrites()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        short session = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "enqueue")
                {
                    await ExecuteAsync($"KILL {session}");
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = await OpenAsync())
        {
            session = await SessionOfAsync(connection);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await Assert.ThrowsAsync<SqlException>(
                async () => await store.EnqueueAsync(Job("enqueued"), T0, transaction));
        }

        Assert.Equal(before, await RowsAsync());
    }

    private static async Task<(string FailingTable, Func<SqlTransaction, Task> Act)> ArrangeAsync(SqlServerJobStore store, string write)
    {
        switch (write)
        {
            case "enqueue a job":
                return ("job_transitions", async transaction => await store.EnqueueAsync(Job("enqueued"), T0, transaction));
            case "enqueue a workflow":
                return ("job_transitions", async transaction => await store.EnqueueWorkflowAsync(
                    new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [Job("member")] }, T0, transaction));
            case "reschedule a job":
            {
                var job = Job("rescheduled") with { DueTime = T0.AddDays(1) };
                Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
                return ("operator_audit", async transaction => await store.RescheduleAsync(job.JobId, T0.AddDays(2), "alice", T0, transaction));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    // A constraint conflict rolls back only its own statement and leaves the transaction open. A run that died before
    // the drop left its constraint behind, so any copy goes first.
    private static async Task<IAsyncDisposable> FailWritesToAsync(string table)
    {
        await ExecuteAsync(
            $"""
            DECLARE @drop nvarchar(max) = N'';
            SELECT @drop += N'ALTER TABLE backwave.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT bw_test_refuse_writes;'
            FROM sys.check_constraints WHERE name = N'bw_test_refuse_writes' AND schema_id = SCHEMA_ID(N'backwave');
            EXEC sys.sp_executesql @drop;
            ALTER TABLE backwave.{table} WITH NOCHECK ADD CONSTRAINT bw_test_refuse_writes CHECK (1 = 0);
            """);
        return new DropConstraint(table);
    }

    private sealed class DropConstraint(string table) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await ExecuteAsync($"ALTER TABLE backwave.{table} DROP CONSTRAINT bw_test_refuse_writes");
    }

    private static Task ResetCallersOrdersAsync() => ExecuteAsync(
        """
        IF OBJECT_ID('dbo.callers_orders') IS NULL CREATE TABLE dbo.callers_orders (order_id uniqueidentifier PRIMARY KEY);
        DELETE FROM dbo.callers_orders;
        """);

    private static async Task<List<Guid>> CallersOrdersAsync()
    {
        await using var connection = await OpenAsync();
        await using var select = new SqlCommand("SELECT order_id FROM dbo.callers_orders", connection);
        await using var reader = await select.ExecuteReaderAsync();
        var orders = new List<Guid>();
        while (await reader.ReadAsync())
        {
            orders.Add(reader.GetGuid(0));
        }
        return orders;
    }

    private static async Task<short> SessionOfAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT @@SPID", connection);
        return (short)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> RowsAsync()
    {
        await using var connection = await OpenAsync();
        var tables = new List<string>();
        await using (var list = new SqlCommand("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('backwave')", connection))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var select = new SqlCommand($"SELECT * FROM backwave.[{table}]", connection);
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add($"{table}: {string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.GetValue(i))))}");
            }
        }
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Cell(object value) => value switch
    {
        DBNull => "null",
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "caller-probe", "{}"u8.ToArray(), queue, T0);
}
