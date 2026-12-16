using System.Globalization;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

[Collection("oracle")]
public sealed class OracleCallerTransactionTests
{
    private const string WaitKey = "approve";
    private const int Deadlock = 60;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("apply a control")]
    [InlineData("reserve a budget")]
    [InlineData("post a signal that wakes a successor")]
    [InlineData("start a run")]
    [InlineData("continue a run")]
    [InlineData("record a decision")]
    [InlineData("append governance records")]
    public async Task AWriteThatFailsAfterItsFirstStatement_LeavesNoneOfItsWrites_WhenTheCallerCommits(string write)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (failingTable, act) = await ArrangeAsync(store, write);
        var before = await RowsAsync();

        await using (await FailWritesToAsync(failingTable))
        {
            await using var connection = await OracleTestDatabase.OpenAsync();
            await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
            var error = await Assert.ThrowsAsync<OracleException>(() => act(transaction));
            Assert.Equal(Deadlock, error.Number);
            await transaction.CommitAsync();
        }

        Assert.Equal(before, await RowsAsync());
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
