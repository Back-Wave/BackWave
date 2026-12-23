using System.Globalization;
using BackWave.Conformance;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// With XACT_ABORT off, SQL Server rolls back only the statement that failed, so a caller that catches the error and
/// commits would otherwise keep the write's earlier statements.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerCallerTransactionTests
{
    private const int LockTimeout = 1222;
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("apply a control")]
    [InlineData("lift a control")]
    [InlineData("reserve a budget")]
    [InlineData("settle a reservation")]
    [InlineData("release a reservation")]
    [InlineData("set a budget with its job")]
    [InlineData("set a run's budget with its job")]
    [InlineData("post a signal that wakes a successor")]
    [InlineData("hold a slot")]
    [InlineData("start a run")]
    [InlineData("continue a run")]
    [InlineData("record a decision")]
    [InlineData("append governance records")]
    [InlineData("enqueue a job")]
    [InlineData("enqueue a workflow")]
    [InlineData("reschedule a job")]
    public async Task AWriteThatFailsAfterItsFirstStatement_LeavesNoneOfItsWrites_AndTheCallersEarlierWriteCommits(string write)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (failingTable, act) = await ArrangeAsync(store, write);
        var callersWorkflow = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = callersWorkflow, Members = [Job("caller")] }, T0));
        var before = await RowsAsync();

        await using (await FailWritesToAsync(failingTable))
        {
            await using var connection = await OpenWithALockTimeoutAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            Assert.Equal(StateBlobPutResult.Stored, await store.PutStateBlobAsync(callersWorkflow, Address(7), "caller"u8.ToArray(), transaction));
            var error = await Assert.ThrowsAsync<SqlException>(() => act(transaction));
            Assert.Equal(LockTimeout, error.Number);
            await transaction.CommitAsync();
        }

        var after = await RowsAsync();
        Assert.Equal(InboxWrites.Contains(write) ? 1 : 0, InboxRows(after).Except(InboxRows(before)).Count());
        var (kept, keptBefore) = (after.Except(InboxRows(after)).ToList(), before.Except(InboxRows(before)).ToList());
        var callersRow = Assert.Single(kept.Except(keptBefore));
        Assert.StartsWith("state_blobs: ", callersRow);
        Assert.Equal(keptBefore, kept.Where(row => row != callersRow));
    }

    private static readonly HashSet<string> InboxWrites =
        ["set a run's budget with its job", "post a signal that wakes a successor", "hold a slot", "continue a run"];

    private static IEnumerable<string> InboxRows(List<string> rows) => rows.Where(row => row.StartsWith("agent_inboxes: ", StringComparison.Ordinal));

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

        await using (var connection = await SqlServerTestDatabase.OpenAsync())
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
        await using var rival = await SqlServerTestDatabase.OpenAsync();
        await using var rivalTransaction = (SqlTransaction)await rival.BeginTransactionAsync();
        var session = 0;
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

        await using (var connection = await SqlServerTestDatabase.OpenAsync())
        {
            session = connection.ServerProcessId;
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

    private static async Task CommitOnceBlockedAsync(int session, SqlTransaction transaction)
    {
        await using var probe = await SqlServerTestDatabase.OpenAsync();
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
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        callers = connection;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await store.EnqueueAsync(Job("enqueued"), T0, transaction));
    }

    // Another session kills the caller's session partway. The server rolls back the whole transaction, so the
    // rollback to the savepoint fails too. The test does not dispose the transaction: SqlTransaction.Dispose sends a
    // rollback, and it throws if SqlClient has marked the connection closed but has not yet ended the transaction.
    // Whether it has done that at dispose time is a race. Closing the connection ends the transaction in both cases.
    [Theory]
    [InlineData("enqueue")]
    [InlineData("signal-post")]
    public async Task AWriteWhoseSessionIsKilledPartway_ThrowsItsOwnFault_AndLeavesNoneOfItsWrites(string failpoint)
    {
        var workflowId = await WaitingSuccessorAsync(await SqlServerTestDatabase.CreateFreshStoreAsync());
        var session = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == failpoint)
                {
                    await using var admin = await SqlServerTestDatabase.OpenAsync();
                    await using var kill = new SqlCommand($"KILL {session}", admin);
                    await kill.ExecuteNonQueryAsync();
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = new SqlConnection(
            new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await connection.OpenAsync();
            session = connection.ServerProcessId;
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await Assert.ThrowsAsync<SqlException>(async () =>
            {
                if (failpoint == "enqueue")
                {
                    await store.EnqueueAsync(Job("enqueued"), T0, transaction);
                }
                else
                {
                    await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction);
                }
            });
        }

        Assert.Equal(before, await RowsAsync());
    }

    public static TheoryData<string, int> Repeats()
    {
        var data = new TheoryData<string, int>();
        for (var i = 0; i < 25; i++)
        {
            data.Add("enqueue", i);
            data.Add("signal-post", i);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task LoopOldDispose(string failpoint, int repeat)
    {
        var workflowId = await WaitingSuccessorAsync(await SqlServerTestDatabase.CreateFreshStoreAsync());
        var session = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == failpoint)
                {
                    await using var admin = await SqlServerTestDatabase.OpenAsync();
                    await using var kill = new SqlCommand($"KILL {session}", admin);
                    await kill.ExecuteNonQueryAsync();
                    if (repeat >= 0)
                    {
                        for (var i = 0; i < 4 * Environment.ProcessorCount; i++)
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(_ => Thread.Sleep(1000), null);
                        }
                    }
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = new SqlConnection(
            new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await connection.OpenAsync();
            session = connection.ServerProcessId;
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await Assert.ThrowsAsync<SqlException>(async () =>
            {
                if (failpoint == "enqueue")
                {
                    await store.EnqueueAsync(Job("enqueued"), T0, transaction);
                }
                else
                {
                    await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction);
                }
            });
        }

        Assert.Equal(before, await RowsAsync());
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task LoopNewNoDispose(string failpoint, int repeat)
    {
        var workflowId = await WaitingSuccessorAsync(await SqlServerTestDatabase.CreateFreshStoreAsync());
        var session = 0;
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == failpoint)
                {
                    await using var admin = await SqlServerTestDatabase.OpenAsync();
                    await using var kill = new SqlCommand($"KILL {session}", admin);
                    await kill.ExecuteNonQueryAsync();
                    if (repeat >= 0)
                    {
                        for (var i = 0; i < 4 * Environment.ProcessorCount; i++)
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(_ => Thread.Sleep(1000), null);
                        }
                    }
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = new SqlConnection(
            new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await connection.OpenAsync();
            session = connection.ServerProcessId;
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await Assert.ThrowsAsync<SqlException>(async () =>
            {
                if (failpoint == "enqueue")
                {
                    await store.EnqueueAsync(Job("enqueued"), T0, transaction);
                }
                else
                {
                    await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction);
                }
            });
        }

        Assert.Equal(before, await RowsAsync());
    }

    private static async Task<(string FailingTable, Func<SqlTransaction, Task> Act)> ArrangeAsync(SqlServerJobStore store, string write)
    {
        switch (write)
        {
            case "apply a control":
                return ("agent_audit", async transaction => await store.ApplyControlAsync(Control(), null, T0, transaction));
            case "lift a control":
            {
                var control = Control();
                Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0));
                return ("agent_audit", async transaction => await store.LiftControlAsync(control.ControlId, "bob", null, T0, transaction));
            }
            case "reserve a budget":
            {
                var (_, reservation) = await BudgetAndReservationAsync(store);
                return ("agent_budget_reservation_lines", async transaction => await store.ReserveAsync(reservation, T0, transaction));
            }
            case "settle a reservation":
            {
                var (_, reservation) = await BudgetAndReservationAsync(store);
                Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
                return ("agent_budget_reservations", async transaction => await store.SettleAsync(reservation.ReservationId, 3, transaction));
            }
            case "release a reservation":
            {
                var (_, reservation) = await BudgetAndReservationAsync(store);
                Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
                return ("agent_budget_reservation_lines", async transaction => await store.ReleaseAsync(reservation.ReservationId, transaction));
            }
            case "set a budget with its job":
            {
                var budget = new NewBudget { BudgetKey = "set", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10 };
                return ("job_transitions", async transaction => await store.SetBudgetAsync(budget, Job("budget-job"), T0, transaction));
            }
            case "set a run's budget with its job":
            {
                var runId = Guid.NewGuid();
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
                    new WorkflowDefinition { WorkflowId = runId, Members = [Job($"run-budget-{runId:N}")] }, T0));
                var budget = new NewBudget
                {
                    BudgetKey = $"run-{runId:N}/set", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10, WorkflowId = runId,
                };
                return ("job_transitions", async transaction => await store.SetBudgetAsync(budget, Job("budget-job"), T0, transaction));
            }
            case "post a signal that wakes a successor":
            {
                var workflowId = await WaitingSuccessorAsync(store);
                return ("agent_signals", async transaction => await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction));
            }
            case "hold a slot":
            {
                var workflowId = Guid.NewGuid();
                var queue = $"held-{workflowId:N}";
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
                    new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
                var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
                var hold = new ControlHoldRequest
                {
                    WorkflowId = workflowId,
                    SlotId = slot.JobId,
                    Attempt = slot.Attempt,
                    Successor = Job(queue) with { Parents = [slot.JobId] },
                    Reason = HoldReason.Paused,
                    ControlId = Guid.NewGuid(),
                };
                return ("agent_holds", async transaction => await store.HoldAsync(hold, T0, transaction));
            }
            case "start a run":
            {
                var runId = Guid.NewGuid();
                return ("agent_run_attributes", async transaction => await store.StartRunAsync(
                    new WorkflowDefinition { WorkflowId = runId, Members = [Job($"run-{runId:N}")] },
                    T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))], transaction: transaction));
            }
            case "continue a run":
            {
                var (runId, queue) = await LeasedRunWithItsInboxAndASignalAsync(store);
                var continuation = new RunContinuation
                {
                    RunId = runId,
                    From = runId,
                    Segment = new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [Job(queue)] },
                    Attributes = [],
                    States = [Address(1)],
                    OutputAddress = Address(2),
                    Output = "output"u8.ToArray(),
                };
                return ("agent_run_continuations", async transaction => await store.ContinueRunAsync(continuation, T0, transaction));
            }
            case "record a decision":
            {
                var slot = await LeaseSlotAsync(store);
                var decision = new GovernanceRecord
                {
                    RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
                    Kind = GovernanceRecordKind.EffectDecision,
                    RunId = Guid.NewGuid(),
                    RunAttributes = [new RunAttribute("tenant", "acme")],
                    ExecutionId = slot.JobId,
                    Attempt = slot.Attempt,
                    ActionId = slot.JobId,
                    ActorKind = GovernanceActorKind.Agent,
                    Decision = GovernanceDecision.Allow,
                    ControlEpoch = 0,
                };
                return ("agent_audit_run_attributes", async transaction => await store.RecordDecisionAsync(decision, T0, transaction));
            }
            case "append governance records":
            {
                var record = new GovernanceRecord
                {
                    RecordId = Guid.NewGuid(),
                    Kind = GovernanceRecordKind.GrantChange,
                    RunId = Guid.NewGuid(),
                    RunAttributes = [new RunAttribute("tenant", "acme")],
                    ActorKind = GovernanceActorKind.Application,
                    Actor = "alice",
                };
                return ("agent_audit_run_attributes", async transaction => await store.AppendGovernanceRecordsAsync([record], T0, transaction));
            }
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

    // Another session holds the table in a shared table lock, which lets a read or an update-locking read of it pass
    // and makes every insert, update, or delete of it wait. The caller's session times its lock waits out, so that
    // write fails with 1222, a statement-level error that leaves the transaction open.
    private static async Task<IAsyncDisposable> FailWritesToAsync(string table)
    {
        var connection = await SqlServerTestDatabase.OpenAsync();
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var hold = new SqlCommand($"SELECT COUNT(*) FROM backwave.[{table}] WITH (TABLOCK, HOLDLOCK)", connection, transaction);
        await hold.ExecuteScalarAsync();
        return new ReleaseTable(connection, transaction);
    }

    private sealed class ReleaseTable(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await connection.DisposeAsync();
        }
    }

    // Unpooled, so the lock timeout leaves with the connection.
    private static async Task<SqlConnection> OpenWithALockTimeoutAsync()
    {
        var connection = new SqlConnection(
            new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var timeout = new SqlCommand("SET LOCK_TIMEOUT 1000", connection);
        await timeout.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task<List<string>> RowsAsync()
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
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

    private static async Task<(NewBudget Budget, BudgetReservation Reservation)> BudgetAndReservationAsync(SqlServerJobStore store)
    {
        var budget = new NewBudget { BudgetKey = "held", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10 };
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var slot = await LeaseSlotAsync(store);
        return (budget, new BudgetReservation
        {
            ReservationId = Guid.NewGuid(),
            WorkflowId = slot.JobId,
            JobId = slot.JobId,
            Attempt = slot.Attempt,
            Bound = 6,
            Lines = [budget],
        });
    }

    private static async Task<(Guid RunId, string Queue)> LeasedRunWithItsInboxAndASignalAsync(SqlServerJobStore store)
    {
        var runId = Guid.NewGuid();
        var queue = $"run-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job(queue)] },
            T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
        Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(runId), T0));
        return (runId, queue);
    }

    private static async Task<Guid> WaitingSuccessorAsync(SqlServerJobStore store)
    {
        var workflowId = Guid.NewGuid();
        var queue = $"inbox-{workflowId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var request = new WaitRequest
        {
            WorkflowId = workflowId,
            SlotId = slot.JobId,
            WaitKey = WaitKey,
            Successor = Job(queue) with { DueTime = T0.AddDays(1), Parents = [slot.JobId] },
        };
        Assert.IsType<WaitDecision.Held>(await store.DecideAsync(request, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        return workflowId;
    }

    private static async Task<JobRecord> LeaseSlotAsync(SqlServerJobStore store)
    {
        var job = Job($"slot-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, TimeSpan.FromMinutes(5), T0)));
    }

    private static NewControl Control() => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = ControlScopeKind.Attribute,
        ScopeKey = "tenant",
        ScopeValue = "acme",
        Verb = ControlVerb.Cancel,
        Actor = "alice",
        Reason = "incident",
    };

    private static SignalPost Signal(Guid workflowId) => new()
    {
        RunId = workflowId,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = WaitKey,
        DedupeKey = "go",
        Payload = "yes"u8.ToArray(),
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "caller-probe", "{}"u8.ToArray(), queue, T0);

    private static byte[] Address(byte seed) => Enumerable.Repeat(seed, StateBlobAddress.Length).ToArray();
}
