using System.Globalization;
using BackWave.Conformance;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

[Collection("oracle")]
public sealed class OracleCallerTransactionTests
{
    private const string WaitKey = "approve";
    private const int Deadlock = 60;
    private const int ResourceBusy = 54;
    private const int SessionKilled = 28;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("apply a control")]
    [InlineData("reserve a budget")]
    [InlineData("post a signal that wakes a successor")]
    [InlineData("start a run")]
    [InlineData("start a run with its summary")]
    [InlineData("continue a run")]
    [InlineData("record a decision")]
    [InlineData("append governance records")]
    [InlineData("enqueue a job")]
    [InlineData("enqueue a workflow")]
    [InlineData("reschedule a job")]
    public async Task AWriteThatFailsAfterItsFirstStatement_LeavesNoneOfItsWrites_AndTheCallersEarlierWriteCommits(string write)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (failingTable, act) = await ArrangeAsync(store, write);
        var callersWorkflow = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = callersWorkflow, Members = [Job("caller")] }, T0));
        var before = await RowsAsync();

        await using (await FailWritesToAsync(failingTable))
        {
            await using var connection = await OracleTestDatabase.OpenAsync();
            await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
            Assert.Equal(StateBlobPutResult.Stored, await store.PutStateBlobAsync(callersWorkflow, Address(7), "caller"u8.ToArray(), transaction));
            var error = await Assert.ThrowsAsync<OracleException>(() => act(transaction));
            Assert.Equal(Deadlock, error.Number);
            await transaction.CommitAsync();
        }

        var after = await RowsAsync();
        var callersRow = Assert.Single(after.Except(before));
        Assert.StartsWith("STATE_BLOBS: ", callersRow);
        Assert.Equal(before, after.Where(row => row != callersRow));
    }

    [Fact]
    public async Task AWorkflowEnqueueThatFindsADuplicateMemberPartway_LeavesNoneOfItsWrites()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var first = Job("members");
        var second = Job("members") with { Parents = [first.JobId] };
        var racing = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "workflow-apply")
                {
                    Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(second with { Parents = [] }, T0));
                }
            },
        });
        var before = await RowsAsync();

        await using (var connection = await OracleTestDatabase.OpenAsync())
        await using (var transaction = (OracleTransaction)await connection.BeginTransactionAsync())
        {
            Assert.Equal(WorkflowEnqueueResult.DuplicateMember, await racing.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [first, second] }, T0, transaction));
            await transaction.CommitAsync();
        }

        var after = await RowsAsync();
        Assert.All(after.Except(before), row => Assert.Contains(Convert.ToHexString(second.JobId.ToByteArray()), row));
        Assert.DoesNotContain(after, row => row.Contains(Convert.ToHexString(first.JobId.ToByteArray()), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWriteWhoseRollbackFailsWithANonOracleError_ThrowsTheWritesOwnFault()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        OracleConnection? callers = null;
        var store = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "signal-post")
                {
                    await callers!.CloseAsync();
                    throw new FaultInjectedException(name);
                }
            },
        });
        var workflowId = await WaitingSuccessorAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        callers = connection;
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<FaultInjectedException>(
            async () => await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction));
    }

    // The run's inbox row is the first lock of every inbox write. A caller that goes on to write the run's other rows
    // takes them after it, in the order every other inbox write takes them, also when the write kept nothing.
    [Theory]
    [InlineData("post a signal to an ended run")]
    [InlineData("hold a slot of an ended run")]
    [InlineData("deny a signal of an ended run")]
    [InlineData("expire no signal")]
    [InlineData("set a budget of an ended run")]
    [InlineData("continue an ended run")]
    public async Task AnInboxWriteThatKeepsNothing_HoldsTheRunsInboxRow_UntilTheCallerCommits(string write)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();

        await WriteNothingAsync(store, write, runId, transaction);

        await AssertTheInboxRowIsHeldUntilTheCommitAsync(runId, transaction);
    }

    [Fact]
    public async Task AnInboxWriteThatFails_HoldsTheRunsInboxRow_UntilTheCallerCommits()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var workflowId = await WaitingSuccessorAsync(store);
        await using var failing = await FailWritesToAsync("agent_signals");
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();

        var error = await Assert.ThrowsAsync<OracleException>(
            async () => await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction));
        Assert.Equal(Deadlock, error.Number);

        await AssertTheInboxRowIsHeldUntilTheCommitAsync(workflowId, transaction);
    }

    // The rollback to the savepoint fails too when the session is gone. The caller must see the fault that ended the
    // session, which is transient, so a host retries the work.
    [Fact]
    public async Task AWriteWhoseSessionIsKilledPartway_ThrowsTheKill_AsATransientFault()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        await using var connection = new OracleConnection(
            new OracleConnectionStringBuilder(OracleTestDatabase.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        var session = await SessionAsync(connection);
        var store = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "signal-post" ? KillAsync(session) : Task.CompletedTask,
        });
        var workflowId = await WaitingSuccessorAsync(store);
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();

        var error = await Assert.ThrowsAsync<OracleException>(
            async () => await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction));

        Assert.Equal(SessionKilled, error.Number);
        Assert.True(store.IsTransientFault(error));
    }

    private static async Task<string> SessionAsync(OracleConnection connection)
    {
        await using var command = new OracleCommand(
            "SELECT sid || ',' || serial# FROM v$session WHERE sid = SYS_CONTEXT('USERENV', 'SID')", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task KillAsync(string session)
    {
        await using var admin = new OracleConnection(OracleTestDatabase.SystemConnectionString);
        await admin.OpenAsync();
        await using var kill = new OracleCommand($"ALTER SYSTEM KILL SESSION '{session}'", admin);
        await kill.ExecuteNonQueryAsync();
    }

    private static async Task WriteNothingAsync(OracleJobStore store, string write, Guid runId, OracleTransaction transaction)
    {
        switch (write)
        {
            case "post a signal to an ended run":
                Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(runId), T0, transaction));
                break;
            case "hold a slot of an ended run":
                Assert.IsType<WaitDecision.RunEnded>(await store.HoldAsync(
                    new ControlHoldRequest
                    {
                        WorkflowId = runId,
                        SlotId = Guid.NewGuid(),
                        Attempt = 1,
                        Successor = Job("held"),
                        Reason = HoldReason.Paused,
                        ControlId = Guid.NewGuid(),
                    },
                    T0, transaction));
                break;
            case "deny a signal of an ended run":
                Assert.Equal(SignalDenyResult.NotLive, await store.DenySignalAsync(runId, Guid.NewGuid(), Guid.NewGuid(), T0, transaction));
                break;
            case "expire no signal":
                Assert.Equal(0, await store.ExpireSignalsAsync(runId, WaitKey, long.MaxValue, T0, transaction));
                break;
            case "set a budget of an ended run":
                Assert.Equal(BudgetSetResult.NotFound, await store.SetBudgetAsync(
                    new NewBudget { BudgetKey = "run", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10, WorkflowId = runId },
                    null, T0, transaction));
                break;
            case "continue an ended run":
                Assert.Equal(WorkflowEnqueueResult.WorkflowNotFound, await store.ContinueRunAsync(
                    new RunContinuation
                    {
                        RunId = runId,
                        From = runId,
                        Segment = new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [Job("next")] },
                        Attributes = [],
                        States = [],
                        OutputAddress = Address(2),
                        Output = "output"u8.ToArray(),
                    },
                    T0, transaction));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    private static async Task AssertTheInboxRowIsHeldUntilTheCommitAsync(Guid runId, OracleTransaction transaction)
    {
        await using var other = await OracleTestDatabase.OpenAsync();
        await using var probe = (OracleTransaction)await other.BeginTransactionAsync();
        var busy = await Assert.ThrowsAsync<OracleException>(() => LockInboxNowaitAsync(other, probe, runId));
        Assert.Equal(ResourceBusy, busy.Number);

        await transaction.CommitAsync();

        Assert.Equal(1, await LockInboxNowaitAsync(other, probe, runId));
    }

    private static async Task<int> LockInboxNowaitAsync(OracleConnection connection, OracleTransaction transaction, Guid runId)
    {
        await using var command = new OracleCommand(
            "SELECT run_id FROM backwave.agent_inboxes WHERE run_id = :id FOR UPDATE NOWAIT", connection) { Transaction = transaction };
        command.Parameters.Add(new OracleParameter("id", OracleDbType.Raw) { Value = runId.ToByteArray() });
        var locked = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            locked++;
        }
        return locked;
    }

    private static async Task<(string FailingTable, Func<OracleTransaction, Task> Act)> ArrangeAsync(OracleJobStore store, string write)
    {
        switch (write)
        {
            case "apply a control":
                return ("agent_audit", async transaction => await store.ApplyControlAsync(Control(), null, T0, transaction));
            case "reserve a budget":
            {
                var budget = new NewBudget { BudgetKey = "held", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10 };
                Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
                var slot = await LeaseSlotAsync(store);
                var reservation = new BudgetReservation
                {
                    ReservationId = Guid.NewGuid(),
                    WorkflowId = slot.JobId,
                    JobId = slot.JobId,
                    Attempt = slot.Attempt,
                    Bound = 6,
                    Lines = [budget],
                };
                return ("agent_budget_reservation_lines", async transaction => await store.ReserveAsync(reservation, T0, transaction));
            }
            case "post a signal that wakes a successor":
            {
                var workflowId = await WaitingSuccessorAsync(store);
                return ("agent_signals", async transaction => await store.PostSignalAsync(Signal(workflowId), T0.AddMinutes(1), transaction));
            }
            case "start a run":
            {
                var runId = Guid.NewGuid();
                return ("agent_run_attributes", async transaction => await store.StartRunAsync(
                    new WorkflowDefinition { WorkflowId = runId, Members = [Job($"run-{runId:N}")] },
                    T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))], transaction: transaction));
            }
            case "start a run with its summary":
            {
                var runId = Guid.NewGuid();
                var summary = new RunSummaryValues { RunId = runId, Segment = runId, Agent = "triage", Version = 1, Status = 0, StartedAt = T0 };
                return ("agent_runs", async transaction => await store.StartRunAsync(
                    new WorkflowDefinition { WorkflowId = runId, Members = [Job($"run-{runId:N}")] },
                    T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))], summary: summary,
                    transaction: transaction));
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

    // Fails every write to the table as Oracle fails the statement of a deadlock victim: with ORA-00060, and with the
    // transaction still open.
    private static async Task<IAsyncDisposable> FailWritesToAsync(string table)
    {
        await ExecuteAsync(
            $"""
             CREATE OR REPLACE TRIGGER backwave.bw_test_deadlock_victim
             BEFORE INSERT OR UPDATE OR DELETE ON backwave.{table}
             DECLARE
                 deadlock EXCEPTION;
                 PRAGMA EXCEPTION_INIT(deadlock, -{Deadlock});
             BEGIN
                 RAISE deadlock;
             END;
             """);
        return new DropTrigger();
    }

    private sealed class DropTrigger : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await ExecuteAsync("DROP TRIGGER backwave.bw_test_deadlock_victim");
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var command = new OracleCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> RowsAsync()
    {
        await using var connection = await OracleTestDatabase.OpenAsync();
        var tables = new List<string>();
        await using (var list = new OracleCommand("SELECT table_name FROM user_tables WHERE dropped = 'NO'", connection))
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
            await using var select = new OracleCommand($"SELECT * FROM \"{table}\"", connection);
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

    private static async Task<(Guid RunId, string Queue)> LeasedRunWithItsInboxAndASignalAsync(OracleJobStore store)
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

    private static async Task<Guid> WaitingSuccessorAsync(OracleJobStore store)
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

    private static async Task<JobRecord> LeaseSlotAsync(OracleJobStore store)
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
