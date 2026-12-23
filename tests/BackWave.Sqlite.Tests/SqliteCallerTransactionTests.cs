using System.Globalization;
using BackWave.Storage;
using Microsoft.Data.Sqlite;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteCallerTransactionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly NewBudget Counting = new() { BudgetKey = "counting", Mode = BudgetMode.Soft, Unit = "tokens" };

    private sealed record Op(Func<SqliteConnection, Task> FailLastStatement, Func<SqliteTransaction, Task> Run);

    private static readonly Dictionary<string, Func<SqliteJobStore, Task<Op>>> Ops = new()
    {
        [nameof(IStateBlobStore.PutStateBlobAsync)] = PutStateBlobAsync,
        [nameof(IRunIndexStore.StartRunAsync)] = StartRunAsync,
        [nameof(ISignalInboxStore.PostSignalAsync)] = PostSignalAsync,
        [nameof(ISignalInboxStore.HoldAsync)] = HoldAsync,
        [nameof(IAgentControlStore.ApplyControlAsync)] = ApplyControlAsync,
        [nameof(IAgentControlStore.LiftControlAsync)] = LiftControlAsync,
        [nameof(IGovernanceAuditStore.RecordDecisionAsync)] = RecordDecisionAsync,
        [nameof(IGovernanceAuditStore.AppendGovernanceRecordsAsync)] = AppendGovernanceRecordsAsync,
        [nameof(IBudgetStore.ReserveAsync)] = ReserveAsync,
        [nameof(IBudgetStore.SettleAsync)] = SettleAsync,
        [nameof(IBudgetStore.ReleaseAsync)] = ReleaseAsync,
        [nameof(IBudgetStore.SetBudgetAsync)] = SetBudgetAsync,
    };

    public static TheoryData<string> OpNames => new(Ops.Keys);

    [Theory]
    [MemberData(nameof(OpNames))]
    public async Task A_fault_at_the_ops_last_statement_leaves_none_of_its_writes_and_keeps_the_callers(string name)
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        var op = await Ops[name](temp.Store);
        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        await caller.OpenAsync();
        await ExecuteAsync(caller, "CREATE TABLE caller_orders (order_id TEXT NOT NULL)");
        var before = await StoreRowsAsync(caller);
        await op.FailLastStatement(caller);

        await using (var transaction = caller.BeginTransaction())
        {
            await ExecuteAsync(caller, "INSERT INTO caller_orders (order_id) VALUES ('order-1')", transaction);
            var fault = await Assert.ThrowsAsync<SqliteException>(() => op.Run(transaction));
            Assert.Contains("injected", fault.Message);
            await transaction.CommitAsync();
        }

        var after = await StoreRowsAsync(caller);
        var (left, lost) = (after.Except(before), before.Except(after));
        Assert.Empty(left);
        Assert.Empty(lost);
        Assert.Equal("order-1", await ScalarAsync(caller, "SELECT order_id FROM caller_orders"));
    }

    [Fact]
    public async Task A_fault_that_ends_the_callers_whole_transaction_surfaces_as_itself()
    {
        await using var temp = TempSqliteStore.Create();
        await SqliteMigrator.MigrateAsync($"Data Source={temp.Path}");
        var op = await StartRunAsync(temp.Store);
        await using var caller = new SqliteConnection($"Data Source={temp.Path}");
        await caller.OpenAsync();
        await FailBefore("INSERT", "backwave_agent_budgets", raise: "ROLLBACK")(caller);
        await using var transaction = caller.BeginTransaction();

        var fault = await Assert.ThrowsAsync<SqliteException>(() => op.Run(transaction));

        Assert.Contains("injected", fault.Message);
    }

    private static async Task<Op> PutStateBlobAsync(SqliteJobStore store)
    {
        var workflowId = await WorkflowAsync(store);
        return new(
            FailLastStatement: FailCallOf("changes"),
            Run: transaction => store.PutStateBlobAsync(workflowId, Address(), "state"u8.ToArray(), transaction).AsTask());
    }

    private static Task<Op> StartRunAsync(SqliteJobStore store)
    {
        var runId = Guid.NewGuid();
        var start = new WorkflowDefinition { WorkflowId = runId, Members = [Job()] };
        var budget = Counting with { WorkflowId = runId };
        return Task.FromResult<Op>(new(
            FailLastStatement: FailBefore("INSERT", "backwave_agent_budgets"),
            Run: transaction => store.StartRunAsync(start, T0, Address(), "state"u8.ToArray(), [new("tenant", "acme")], [budget], transaction: transaction).AsTask()));
    }

    private static async Task<Op> PostSignalAsync(SqliteJobStore store)
    {
        var slot = await LeasedSlotAsync(store);
        var wait = WaitFor(slot, deadline: null);
        Assert.IsType<WaitDecision.Held>(await store.DecideAsync(wait, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        var signal = new SignalPost
        {
            RunId = slot.WorkflowId!.Value,
            WorkflowId = slot.WorkflowId!.Value,
            SignalId = Guid.NewGuid(),
            WaitKey = wait.WaitKey,
            DedupeKey = "go",
            Payload = "yes"u8.ToArray(),
        };
        return new(
            FailLastStatement: FailBefore("INSERT", "backwave_agent_signals"),
            Run: transaction => store.PostSignalAsync(signal, T0.AddMinutes(1), transaction).AsTask());
    }

    private static async Task<Op> HoldAsync(SqliteJobStore store)
    {
        var slot = await LeasedSlotAsync(store);
        Assert.IsType<WaitDecision.TimedOut>(await store.DecideAsync(WaitFor(slot, deadline: T0), T0));
        var hold = new ControlHoldRequest
        {
            WorkflowId = slot.WorkflowId!.Value,
            SlotId = slot.JobId,
            Attempt = slot.Attempt,
            Successor = Job(T0.AddDays(1)) with { Parents = [slot.JobId] },
            Reason = HoldReason.Paused,
            ControlId = Guid.NewGuid(),
        };
        return new(
            FailLastStatement: FailBefore("UPDATE", "backwave_agent_timeouts"),
            Run: transaction => store.HoldAsync(hold, T0, transaction).AsTask());
    }

    private static Task<Op> ApplyControlAsync(SqliteJobStore store)
    {
        var control = Control();
        return Task.FromResult<Op>(new(
            FailLastStatement: FailBefore("INSERT", "backwave_job_transitions"),
            Run: transaction => store.ApplyControlAsync(control, Job(), T0, transaction).AsTask()));
    }

    private static async Task<Op> LiftControlAsync(SqliteJobStore store)
    {
        var control = Control();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0));
        return new(
            FailLastStatement: FailBefore("INSERT", "backwave_job_transitions"),
            Run: transaction => store.LiftControlAsync(control.ControlId, "bob", Job(), T0.AddSeconds(1), transaction).AsTask());
    }

    private static async Task<Op> RecordDecisionAsync(SqliteJobStore store)
    {
        var slot = await LeasedSlotAsync(store);
        var decision = Decision(slot, await store.ReadControlEpochAsync()) with
        {
            ApprovalId = Guid.NewGuid(),
            RunAttributes = [new("tenant", "acme")],
        };
        return new(
            FailLastStatement: FailBefore("INSERT", "backwave_agent_audit_run_attributes"),
            Run: transaction => store.RecordDecisionAsync(decision, T0, transaction).AsTask());
    }

    private static Task<Op> AppendGovernanceRecordsAsync(SqliteJobStore store)
    {
        var runId = Guid.NewGuid();
        GovernanceRecord[] records = [Grant(runId), Grant(runId)];
        return Task.FromResult<Op>(new(
            FailLastStatement: FailBefore("INSERT", "backwave_agent_audit_run_attributes"),
            Run: transaction => store.AppendGovernanceRecordsAsync(records, T0, transaction).AsTask()));
    }

    private static async Task<Op> ReserveAsync(SqliteJobStore store)
    {
        var slot = await LeasedSlotAsync(store);
        var reservation = Reservation(slot) with { Decision = Decision(slot, await store.ReadControlEpochAsync()) };
        return new(
            FailLastStatement: FailBefore("INSERT", "backwave_agent_budget_reservation_lines"),
            Run: transaction => store.ReserveAsync(reservation, T0, transaction).AsTask());
    }

    private static async Task<Op> SettleAsync(SqliteJobStore store)
    {
        var reservation = await ReservedAsync(store);
        return new(
            FailLastStatement: FailBefore("UPDATE", "backwave_agent_budget_reservation_lines"),
            Run: transaction => store.SettleAsync(reservation.ReservationId, 4, transaction).AsTask());
    }

    private static async Task<Op> ReleaseAsync(SqliteJobStore store)
    {
        var reservation = await ReservedAsync(store);
        return new(
            FailLastStatement: FailBefore("UPDATE", "backwave_agent_budget_reservation_lines"),
            Run: transaction => store.ReleaseAsync(reservation.ReservationId, transaction).AsTask());
    }

    private static Task<Op> SetBudgetAsync(SqliteJobStore store)
        => Task.FromResult<Op>(new(
            FailLastStatement: FailBefore("INSERT", "backwave_job_transitions"),
            Run: transaction => store.SetBudgetAsync(Counting, Job(), T0, transaction).AsTask()));

    // A TEMP trigger lives on the caller's connection, so the arrange writes and the store's own connections
    // never see it.
    private static Func<SqliteConnection, Task> FailBefore(string statement, string table, string raise = "ABORT")
        => caller => ExecuteAsync(caller, $"CREATE TEMP TRIGGER injected_fault BEFORE {statement} ON {table} BEGIN SELECT RAISE({raise}, 'injected'); END");

    private static Func<SqliteConnection, Task> FailCallOf(string function)
        => caller =>
        {
            caller.CreateFunction<long>(function, () => throw new InvalidOperationException("injected"));
            return Task.CompletedTask;
        };

    private static async Task<Guid> WorkflowAsync(SqliteJobStore store)
    {
        var workflowId = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = workflowId, Members = [Job()] }, T0));
        return workflowId;
    }

    private static async Task<JobRecord> LeasedSlotAsync(SqliteJobStore store)
    {
        var slot = Job() with { Queue = $"slots-{Guid.NewGuid():N}" };
        Assert.Equal(
            WorkflowEnqueueResult.Ok,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = Guid.NewGuid(), Members = [slot] }, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [slot.Queue], 1, TimeSpan.FromMinutes(5), T0)));
    }

    private static async Task<BudgetReservation> ReservedAsync(SqliteJobStore store)
    {
        var reservation = Reservation(await LeasedSlotAsync(store));
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        return reservation;
    }

    private static NewJob Job(DateTimeOffset? dueTime = null) => new(Guid.NewGuid(), "demo", default, "orders", dueTime ?? T0);

    private static byte[] Address() => new byte[StateBlobAddress.Length];

    private static WaitRequest WaitFor(JobRecord slot, DateTimeOffset? deadline) => new()
    {
        WorkflowId = slot.WorkflowId!.Value,
        SlotId = slot.JobId,
        WaitKey = "approve",
        Successor = Job(T0.AddDays(1)) with { Parents = [slot.JobId] },
        Deadline = deadline,
    };

    private static NewControl Control() => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = ControlScopeKind.Attribute,
        ScopeKey = "tenant",
        ScopeValue = "acme",
        Verb = ControlVerb.Disable,
        Actor = "alice",
        Reason = "incident",
        AuditHold = new GovernanceHoldScope.Capability("refund"),
    };

    private static GovernanceRecord Grant(Guid runId) => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.GrantChange,
        RunId = runId,
        ActorKind = GovernanceActorKind.Application,
        Actor = "alice",
        RunAttributes = [new("tenant", "acme")],
    };

    private static GovernanceRecord Decision(JobRecord slot, long epoch) => new()
    {
        RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
        Kind = GovernanceRecordKind.EffectDecision,
        RunId = slot.WorkflowId,
        ExecutionId = slot.JobId,
        Attempt = slot.Attempt,
        ActionId = slot.JobId,
        ActorKind = GovernanceActorKind.Agent,
        Effect = "refund",
        Decision = GovernanceDecision.Allow,
        ControlEpoch = epoch,
    };

    private static BudgetReservation Reservation(JobRecord slot) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = slot.WorkflowId!.Value,
        JobId = slot.JobId,
        Attempt = slot.Attempt,
        Bound = 10,
        Lines = [Counting],
    };

    private static async Task<List<string>> StoreRowsAsync(SqliteConnection connection)
    {
        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name <> 'caller_orders'";
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var select = connection.CreateCommand();
            select.CommandText = $"SELECT * FROM \"{table}\"";
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
                {
                    DBNull => "null",
                    byte[] bytes => Convert.ToHexString(bytes),
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                });
                rows.Add($"{table}: {string.Join(", ", values)}");
            }
        }
        return rows;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
